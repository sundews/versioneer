// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VnrTrustTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Cli;
using Versioneer.Client.Commands;
using Versioneer.Development.Testing;

/// <summary>
/// Trusted publishing with <c>vnr</c> (plan §7.1): <c>vnr trust apply</c> with GitHub ID lookup, and CI jobs that get
/// their OIDC token from GitHub Actions' request endpoint or <c>VERSIONEER_ID_TOKEN</c>.
/// </summary>
public sealed class VnrTrustTests
{
    private const string IdTokenVariable = "VERSIONEER_ID_TOKEN";

    private const string TrustFile = """
        account: acme
        package: nuget/Acme*
        policies:
          - name: release
            issuer: github
            match:
              repository: acme/Acme.Tool
              workflow: .github/workflows/ci.yml
              ref: refs/heads/main
            allow: [stable, prerelease, bump]
        """;

    private readonly Dictionary<string, string> gitHubResponses = [];
    private ScratchDatabase? database;
    private FakeOidcIssuer? issuer;
    private ServerInstance? server;
    private string? gitHubAuthorization;
    private string? directory;

    private ServerInstance Server => this.server!;

    private FakeOidcIssuer Issuer => this.issuer!;

    private string Directory => this.directory!;

    private string Url => this.Server.Client.BaseAddress!.ToString();

    [Before(Test)]
    public async Task InitializeAsync()
    {
        this.directory = System.IO.Directory.CreateTempSubdirectory("vnr-trust-").FullName;
        if (TestDatabase.AdminConnectionString == null)
        {
            return;
        }

        this.database = await ScratchDatabase.CreateAsync();
        try
        {
            this.issuer = await FakeOidcIssuer.StartAsync();
            this.server = await ServerInstance.StartAsync(this.database.ConnectionString, false, this.Issuer.ServerArguments());
            File.WriteAllText(Path.Combine(this.Directory, "admin.pem"), TestKeys.Admin.ExportPkcs8PrivateKeyPem());
            var account = await this.VnrAsync(this.Admin([]), "account", "create", "acme");
            account.Code.Should().Be(0, account.Error);
            File.WriteAllText(Path.Combine(this.Directory, "trust.yml"), TrustFile);
        }
        catch
        {
            await this.DisposeAsync();
            throw;
        }
    }

    [After(Test)]
    public async Task DisposeAsync()
    {
        if (this.server != null)
        {
            await this.server.DisposeAsync();
            this.server = null;
        }

        if (this.issuer != null)
        {
            await this.issuer.DisposeAsync();
            this.issuer = null;
        }

        if (this.database != null)
        {
            await this.database.DisposeAsync();
            this.database = null;
        }

        if (this.directory != null)
        {
            System.IO.Directory.Delete(this.directory, true);
            this.directory = null;
        }
    }

    [Test]
    [RequiresPostgres]
    public async Task A_GitHub_job_gets_versions_through_a_trust_policy_without_secrets()
    {
        this.gitHubResponses["/api/repos/acme/Acme.Tool"] = """{"id":501,"name":"Acme.Tool","owner":{"login":"acme","id":77}}""";
        var apply = await this.VnrAsync(this.Admin(new() { ["GITHUB_API_URL"] = "https://github.test/api", ["GITHUB_TOKEN"] = "gh-token" }), "trust", "apply", "-f", "trust.yml");
        var list = await this.VnrAsync(this.Admin([]), "trust", "list", "--account", "acme");
        this.Issuer.RequestClaims = FakeOidcIssuer.GitHubClaims(runId: "1001");
        var job = this.GitHubJob("1001");

        var first = await this.VnrAsync(job, "next", "-p", "nuget/Acme.Tool", "--stage", "production", "--base", "1.0");
        var rerun = await this.VnrAsync(job, "next", "-p", "nuget/Acme.Tool", "--stage", "production");
        this.Issuer.RequestClaims = FakeOidcIssuer.GitHubClaims(runId: "1002");
        var bump = await this.VnrAsync(this.GitHubJob("1002"), "next", "-p", "nuget/Acme.Tool", "--stage", "production", "--bump", "major");
        var token = await this.VnrAsync(this.GitHubJob("1002"), "token");

        apply.Code.Should().Be(0, apply.Error);
        apply.Out.Trim().Should().Be("nuget/Acme*  release  github  acme/Acme.Tool  ref refs/heads/main  workflow .github/workflows/ci.yml  allow stable,prerelease,bump  pinned acme=77 acme/acme.tool=501");
        this.gitHubAuthorization.Should().Be("Bearer gh-token");
        list.Out.Should().Be(apply.Out);
        first.Out.Trim().Should().Be("1.0.0", first.Error);
        rerun.Out.Trim().Should().Be("1.0.0", rerun.Error);
        rerun.Error.Should().Contain("reused by this run");
        bump.Out.Trim().Should().Be("2.0.0", bump.Error);
        token.Out.Trim().Split('.').Should().HaveCount(3);
    }

    [Test]
    [RequiresPostgres]
    public async Task Accounts_are_created_and_listed_with_the_admin_key()
    {
        var user = await this.VnrAsync(this.Admin([]), "account", "create", "kim", "--kind", "user");
        var again = await this.VnrAsync(this.Admin([]), "account", "create", "acme");
        var list = await this.VnrAsync(this.Admin([]), "account", "list");
        var notAdmin = await this.VnrAsync(new() { ["VERSIONEER_SERVER"] = this.Url }, "account", "list");

        user.Should().Be((0, "kim" + Environment.NewLine, user.Error));
        again.Code.Should().Be(1);
        again.Error.Should().Contain("AccountExists (409)");
        list.Out.Should().MatchRegex(@"^acme  organization  created \d{4}-\d{2}-\d{2}\r?\nkim  user  created ");
        notAdmin.Code.Should().Be(1);
        notAdmin.Error.Should().Contain("(401)");
    }

    [Test]
    [RequiresPostgres]
    public async Task Refused_or_missing_OIDC_tokens_are_explained()
    {
        (await this.VnrAsync(this.Admin([]), "trust", "apply", "-f", "trust.yml", "--no-resolve")).Code.Should().Be(0);
        var otherRepository = this.Issuer.GitHubToken(this.Server.Audience, repository: "acme/Other");
        var variable = new Dictionary<string, string?> { ["VERSIONEER_SERVER"] = this.Url, [IdTokenVariable] = otherRepository };

        var read = await this.VnrAsync(variable, "latest", "-p", "nuget/Acme.Tool");
        var write = await this.VnrAsync(new(variable) { [IdTokenVariable] = this.Issuer.GitHubToken(this.Server.Audience, repository: "acme/Other") }, "next", "-p", "nuget/Acme.Tool", "--stage", "production", "--base", "1.0");
        var noPermission = await this.VnrAsync(new() { ["VERSIONEER_SERVER"] = this.Url, ["GITHUB_ACTIONS"] = "true", ["GITHUB_REF"] = "refs/heads/main", ["GITHUB_RUN_ID"] = "1" }, "next", "-p", "nuget/Acme.Tool", "--stage", "production", "--base", "1.0");
        var badRequestToken = await this.VnrAsync(new(this.GitHubJob("1")) { ["ACTIONS_ID_TOKEN_REQUEST_TOKEN"] = "wrong" }, "next", "-p", "nuget/Acme.Tool", "--stage", "production", "--base", "1.0");
        var noIds = await this.VnrAsync(this.Admin([]), "trust", "apply", "-f", "trust.yml");

        // A read goes on without a token: the anonymous request reaches the server, which doesn't know the package yet.
        read.Code.Should().Be(1);
        read.Error.Should().Contain("vnr: warning: The server refused the VERSIONEER_ID_TOKEN OIDC token: No trust policy matches github repository acme/Other").And.Contain("Continuing without a token.");
        read.Error.Should().Contain("PackageNotFound (404)");
        write.Code.Should().Be(1);
        write.Error.Should().Contain("invalid_grant (400): The server refused the VERSIONEER_ID_TOKEN OIDC token: No trust policy matches github repository acme/Other");
        noPermission.Code.Should().Be(1);
        noPermission.Error.Should().Contain("(401)").And.Contain("give the job 'permissions: id-token: write'");
        badRequestToken.Error.Should().Contain("No OIDC token from GitHub Actions: GitHub Actions refused an OIDC token (401)");
        noIds.Code.Should().Be(0, noIds.Error);
        noIds.Error.Should().Contain("isn't GitHub.com; set GITHUB_API_URL");
    }

    private Dictionary<string, string?> Admin(Dictionary<string, string?> extra) =>
        new(extra) { ["VERSIONEER_SERVER"] = this.Url, ["VERSIONEER_KEY_ID"] = "admin", ["VERSIONEER_PRIVATE_KEY"] = Path.Combine(this.Directory, "admin.pem") };

    private Dictionary<string, string?> GitHubJob(string runId) => new()
    {
        ["VERSIONEER_SERVER"] = this.Url,
        ["GITHUB_ACTIONS"] = "true",
        ["GITHUB_REF"] = "refs/heads/main",
        ["GITHUB_RUN_ID"] = runId,
        ["ACTIONS_ID_TOKEN_REQUEST_URL"] = $"{this.Issuer.Url}/token?api-version=2.0",
        ["ACTIONS_ID_TOKEN_REQUEST_TOKEN"] = FakeOidcIssuer.RequestToken,
    };

    private async Task<(int Code, string Out, string Error)> VnrAsync(Dictionary<string, string?> environment, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var gitHub = new GitHubApi(this.gitHubResponses, x => this.gitHubAuthorization = x);
        var context = new CommandContext
        {
            Out = output,
            Error = error,
            Environment = name => environment.GetValueOrDefault(name),
            WorkingDirectory = this.Directory,
            Handler = gitHub,
            Delay = (_, _) => Task.CompletedTask,
        };
        var code = await Program.RunAsync(args, context, CancellationToken.None);
        return (code, output.ToString(), error.ToString());
    }

    /// <summary>Answers requests to <c>github.test</c> like GitHub's REST API; sends everything else on.</summary>
    private sealed class GitHubApi : DelegatingHandler
    {
        private readonly Dictionary<string, string> responses;
        private readonly Action<string?> authorization;

        public GitHubApi(Dictionary<string, string> responses, Action<string?> authorization)
            : base(new SocketsHttpHandler())
        {
            this.responses = responses;
            this.authorization = authorization;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host != "github.test")
            {
                return base.SendAsync(request, cancellationToken);
            }

            this.authorization(request.Headers.Authorization?.ToString());
            return Task.FromResult(this.responses.TryGetValue(request.RequestUri.AbsolutePath, out var json)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
