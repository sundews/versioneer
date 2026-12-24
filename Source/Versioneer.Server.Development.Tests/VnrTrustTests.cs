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
/// their OIDC token from GitHub Actions' request endpoint or <c>VERSIONEER_ID_TOKEN</c> to take the package's lease with
/// <c>vnr prepare</c>, the call the server authorizes since <c>vnr conclude</c> numbers from git (ADR 0024).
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
            allow: [stable, prerelease]
        """;

    private const string BranchesTrustFile = """
        account: acme
        package: nuget/Acme*
        policies:
          - name: release
            issuer: github
            match:
              repository: acme/Acme.Tool
              ref: refs/heads/main
            allow: [stable]
          - name: branches
            issuer: github
            match:
              repository: acme/Acme.Tool
              ref: "refs/heads/*"
            allow: [prerelease]
        """;

    private readonly Dictionary<string, string> gitHubResponses = [];
    private ScratchDatabase? database;
    private FakeOidcIssuer? issuer;
    private ServerInstance? server;
    private string? gitHubAuthorization;
    private string? directory;
    private ScratchGit? git;

    private ServerInstance Server => this.server!;

    private FakeOidcIssuer Issuer => this.issuer!;

    private string Directory => this.directory!;

    private string Url => this.Server.Client.BaseAddress!.ToString();

    [Before(Test)]
    public async Task InitializeAsync()
    {
        this.directory = System.IO.Directory.CreateTempSubdirectory("vnr-trust-").FullName;
        if (!TestDatabase.IsConfigured())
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

        DeleteDirectory(this.directory);
        this.directory = null;
        DeleteDirectory(this.git == null ? null : Path.GetDirectoryName(this.git.Remote));
        this.git = null;
    }

    [Test]
    [RequiresDatabase]
    public async Task A_GitHub_job_takes_the_lease_through_a_trust_policy_without_secrets()
    {
        this.gitHubResponses["/api/repos/acme/Acme.Tool"] = """{"id":501,"name":"Acme.Tool","owner":{"login":"acme","id":77}}""";
        var apply = await this.VnrAsync(this.Admin(new() { ["GITHUB_API_URL"] = "https://github.test/api", ["GITHUB_TOKEN"] = "gh-token" }), "trust", "apply", "-f", "trust.yml");
        var list = await this.VnrAsync(this.Admin([]), "trust", "list", "--account", "acme");
        this.Issuer.RequestClaims = FakeOidcIssuer.GitHubClaims(runId: "1001");
        var job = this.GitHubJob("1001");

        var git = await this.GitAsync();
        await git.CommitAsync("first");

        var first = await this.ReleaseAsync(job, "--base", "1.0");
        var rerun = await this.ReleaseAsync(job);
        this.Issuer.RequestClaims = FakeOidcIssuer.GitHubClaims(runId: "1002");
        await git.CommitAsync("second");

        // The policy doesn't allow bump: vnr conclude applies the bump itself, and the grant authorizes nothing (ADR 0024).
        var bump = await this.ReleaseAsync(this.GitHubJob("1002"), "--bump", "major");
        var token = await this.VnrAsync(this.GitHubJob("1002"), "token");

        apply.Code.Should().Be(0, apply.Error);
        apply.Out.Trim().Should().Be("nuget/Acme*  release  github  acme/Acme.Tool  ref refs/heads/main  workflow .github/workflows/ci.yml  allow stable,prerelease  pinned acme=77 acme/acme.tool=501");
        this.gitHubAuthorization.Should().Be("Bearer gh-token");
        list.Out.Should().Be(apply.Out);
        first.Version.Should().Be("1.0.0", first.Error);
        rerun.Version.Should().Be("1.0.0", rerun.Error);
        rerun.Error.Should().Contain("Re-run of github.test/acme/Acme.Tool/1001: 1.0.0").And.Contain("reused by this run");
        bump.Version.Should().Be("2.0.0", bump.Error);
        (await git.GitAsync(git.Remote, "for-each-ref", "--format=%(refname)", "refs/versioneer/pending/")).Should().Be("refs/versioneer/pending/v.1.0.0\nrefs/versioneer/pending/v.2.0.0");
        token.Out.Trim().Split('.').Should().HaveCount(3);
    }

    [Test]
    [RequiresDatabase]
    public async Task A_branch_whose_policy_grants_only_prereleases_takes_no_lease_but_numbers_prereleases()
    {
        File.WriteAllText(Path.Combine(this.Directory, "branches.yml"), BranchesTrustFile);
        var apply = await this.VnrAsync(this.Admin([]), "trust", "apply", "-f", "branches.yml", "--no-resolve");
        var git = await this.GitAsync();
        await git.CommitAsync("first");
        this.Issuer.RequestClaims = FakeOidcIssuer.GitHubClaims(gitRef: "refs/heads/feature/x", runId: "3001");
        var job = new Dictionary<string, string?>(this.GitHubJob("3001")) { ["GITHUB_REF"] = "refs/heads/feature/x" };

        var stable = await this.VnrAsync(job, "prepare", "-p", "nuget/Acme.Tool", "--stage", "production", "-o", "{Lease}");
        var prerelease = await this.VnrAsync(job, "conclude", "-p", "nuget/Acme.Tool", "--stage", "dev", "--prerelease-format", "u{DateTime}-{Stage}", "--lease", "none", "--base", "1.0");
        this.Issuer.RequestClaims = FakeOidcIssuer.GitHubClaims(runId: "3002");
        var main = await this.ReleaseAsync(this.GitHubJob("3002"), "--base", "1.0");

        apply.Code.Should().Be(0, apply.Error);
        stable.Code.Should().Be(1);
        stable.Out.Should().BeEmpty();
        stable.Error.Should().Contain("(403)").And.Contain("doesn't allow stable versions of nuget/Acme.Tool");
        prerelease.Code.Should().Be(0, prerelease.Error);
        prerelease.Out.Trim().Should().MatchRegex(@"^1\.0\.0-u\d{8}-\d{6}-dev$");
        main.Version.Should().Be("1.0.0", "the refused prepare left no lease behind: " + main.Error);
        (await git.GitAsync(git.Remote, "for-each-ref", "--format=%(refname)", "refs/versioneer/pending/")).Should().Be("refs/versioneer/pending/v.1.0.0");
    }

    [Test]
    [RequiresDatabase]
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
    [RequiresDatabase]
    public async Task Refused_or_missing_OIDC_tokens_are_explained()
    {
        (await this.VnrAsync(this.Admin([]), "trust", "apply", "-f", "trust.yml", "--no-resolve")).Code.Should().Be(0);
        var otherRepository = this.Issuer.GitHubToken(this.Server.Audience, repository: "acme/Other");
        var variable = new Dictionary<string, string?> { ["VERSIONEER_SERVER"] = this.Url, [IdTokenVariable] = otherRepository };

        var read = await this.VnrAsync(variable, "trust", "list", "--account", "acme");
        var git = await this.GitAsync();
        await git.CommitAsync("first");
        string[] prepare = ["prepare", "-p", "nuget/Acme.Tool", "--stage", "production"];
        var write = await this.VnrAsync(new(variable) { [IdTokenVariable] = this.Issuer.GitHubToken(this.Server.Audience, repository: "acme/Other") }, prepare);
        var noPermission = await this.VnrAsync(new() { ["VERSIONEER_SERVER"] = this.Url, ["GITHUB_ACTIONS"] = "true", ["GITHUB_REF"] = "refs/heads/main", ["GITHUB_RUN_ID"] = "1" }, prepare);
        var badRequestToken = await this.VnrAsync(new(this.GitHubJob("1")) { ["ACTIONS_ID_TOKEN_REQUEST_TOKEN"] = "wrong" }, prepare);
        this.Issuer.RequestClaims = FakeOidcIssuer.GitHubClaims(runId: "2");
        var otherPackage = await this.VnrAsync(this.GitHubJob("2"), "prepare", "-p", "nuget/Other.Tool", "--stage", "production");
        var noIds = await this.VnrAsync(this.Admin([]), "trust", "apply", "-f", "trust.yml");

        read.Code.Should().Be(1);
        read.Error.Should().StartWith("vnr: invalid_grant (400): The server refused the VERSIONEER_ID_TOKEN OIDC token: No trust policy matches github repository acme/Other", "a read doesn't go on without a token, which would hide why it was refused");
        write.Code.Should().Be(1);
        write.Error.Should().Contain("invalid_grant (400): The server refused the VERSIONEER_ID_TOKEN OIDC token: No trust policy matches github repository acme/Other");
        noPermission.Code.Should().Be(1);
        noPermission.Error.Should().Contain("(401)").And.Contain("give the job 'permissions: id-token: write'");
        badRequestToken.Error.Should().Contain("No OIDC token from GitHub Actions: GitHub Actions refused an OIDC token (401)");
        otherPackage.Code.Should().Be(1);
        otherPackage.Error.Should().Contain("(403)").And.Contain("doesn't allow stable versions of nuget/Other.Tool");
        noIds.Code.Should().Be(0, noIds.Error);
        noIds.Error.Should().Contain("isn't GitHub.com; set GITHUB_API_URL");
    }

    private static void DeleteDirectory(string? path)
    {
        if (path == null)
        {
            return;
        }

        // git makes its object files read-only.
        foreach (var file in System.IO.Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        System.IO.Directory.Delete(path, true);
    }

    private Dictionary<string, string?> Admin(Dictionary<string, string?> extra) =>
        new(extra) { ["VERSIONEER_SERVER"] = this.Url, ["VERSIONEER_KEY_ID"] = "admin", ["VERSIONEER_PRIVATE_KEY"] = Path.Combine(this.Directory, "admin.pem") };

    private Dictionary<string, string?> GitHubJob(string runId) => new()
    {
        ["VERSIONEER_SERVER"] = this.Url,
        ["GITHUB_ACTIONS"] = "true",
        ["GITHUB_REF"] = "refs/heads/main",
        ["GITHUB_RUN_ID"] = runId,
        ["GITHUB_SERVER_URL"] = "https://github.test",
        ["GITHUB_REPOSITORY"] = "acme/Acme.Tool",
        ["ACTIONS_ID_TOKEN_REQUEST_URL"] = $"{this.Issuer.Url}/token?api-version=2.0",
        ["ACTIONS_ID_TOKEN_REQUEST_TOKEN"] = FakeOidcIssuer.RequestToken,
    };

    private async Task<ScratchGit> GitAsync() =>
        this.git ??= await ScratchGit.CreateAsync(this.Directory, System.IO.Directory.CreateTempSubdirectory("vnr-trust-remote-").FullName);

    /// <summary>Runs the release pipeline's prepare and conclude steps of a stable build as the job.</summary>
    private async Task<(string? Version, string Error)> ReleaseAsync(Dictionary<string, string?> job, params string[] conclude)
    {
        var prepared = await this.VnrAsync(job, "prepare", "-p", "nuget/Acme.Tool", "--stage", "production", "-o", "{Lease}");
        prepared.Code.Should().Be(0, prepared.Error);
        var concluded = await this.VnrAsync(job, ["conclude", "-p", "nuget/Acme.Tool", "--stage", "production", "--lease", prepared.Out.Trim(), .. conclude]);
        concluded.Code.Should().Be(0, concluded.Error);
        return (concluded.Out.Trim(), prepared.Error + concluded.Error);
    }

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
            StartKeeper = _ => { },
            ReleaseStores = this.git?.ReleaseStores(name => environment.GetValueOrDefault(name)),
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
