// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VnrFeedCredentialTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Cli;
using Versioneer.Client.Commands;
using Versioneer.Development.Testing;

/// <summary>
/// <c>vnr import</c> from feeds that want credentials (ADR 0018) against a real server: <c>vnr</c> reads the feed's
/// credential from the environment and sends it to a fake private registry (<c>private.test</c>, answered by the HTTP
/// handler, which answers 401 without the expected Authorization header), never to the server and never printed.
/// </summary>
public sealed class VnrFeedCredentialTests
{
    private const string Registry = "https://private.test";
    private const string Token = "feed-t0ken-Secret-99";

    private static readonly string NuGetAuthorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("vnr:" + Token));

    private static readonly Dictionary<string, string> Responses = new(StringComparer.Ordinal)
    {
        ["/nuget/v3/index.json"] = $$"""
            {
              "version": "3.0.0",
              "resources": [
                { "@id": "{{Registry}}/nuget/v3/flat/", "@type": "PackageBaseAddress/3.0.0" },
                { "@id": "{{Registry}}/nuget/v3/registration/", "@type": "RegistrationsBaseUrl/3.6.0" }
              ]
            }
            """,
        ["/nuget/v3/flat/acme.internal/index.json"] = """{ "versions": ["1.0.0", "1.1.0"] }""",
        ["/nuget/v3/registration/acme.internal/index.json"] = """
            {
              "count": 1,
              "items": [
                {
                  "items": [
                    { "catalogEntry": { "version": "1.0.0", "listed": true, "published": "2026-01-10T08:00:00Z" } },
                    { "catalogEntry": { "version": "1.1.0", "listed": true, "published": "2026-02-10T08:00:00Z" } }
                  ]
                }
              ]
            }
            """,
        ["/npm/@acme%2finternal"] = """
            {
              "name": "@acme/internal",
              "versions": { "2.0.0": {}, "2.1.0": {} },
              "time": {
                "created": "2026-01-01T00:00:00.000Z",
                "modified": "2026-02-01T00:00:00.000Z",
                "2.0.0": "2026-01-01T00:00:00.000Z",
                "2.1.0": "2026-02-01T00:00:00.000Z"
              }
            }
            """,
    };

    private readonly List<(Uri Uri, string? Authorization)> feedRequests = [];
    private readonly List<string> serverTraffic = [];
    private ScratchDatabase? database;
    private ServerInstance? server;
    private string? directory;

    private ServerInstance Server => this.server!;

    private string Directory => this.directory!;

    private string Url => this.Server.Client.BaseAddress!.ToString();

    [Before(Test)]
    public async Task InitializeAsync()
    {
        this.directory = System.IO.Directory.CreateTempSubdirectory("vnr-feed-credentials-").FullName;
        if (TestDatabase.AdminConnectionString == null)
        {
            return;
        }

        this.database = await ScratchDatabase.CreateAsync();
        try
        {
            this.server = await ServerInstance.StartAsync(this.database.ConnectionString);
            File.WriteAllText(Path.Combine(this.Directory, "admin.pem"), TestKeys.Admin.ExportPkcs8PrivateKeyPem());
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
    public async Task Import_sends_VERSIONEER_FEED_TOKEN_to_npm_as_bearer()
    {
        var result = await this.VnrAsync(this.Admin((Variable: "VERSIONEER_FEED_TOKEN", Value: Token)), "import", "-p", "semver/acme-internal", "--from", $"npm:{Registry}/npm", "--name", "@acme/internal");

        result.Code.Should().Be(0, result.Error);
        result.Error.Should().Contain($"Reading npm:{Registry}/npm/ with the credential from VERSIONEER_FEED_TOKEN (bearer, for {Registry}/ only).")
            .And.Contain($"Found 2 version(s) of @acme/internal in npm:{Registry}/npm/.");
        result.Out.Should().Contain("semver/acme-internal: imported 2, already known 0, skipped 0.");
        this.feedRequests.Should().ContainSingle().Which.Authorization.Should().Be("Bearer " + Token);
        this.ShouldNotLeak(result);
    }

    [Test]
    [RequiresPostgres]
    public async Task Import_sends_VERSIONEER_FEED_TOKEN_to_NuGet_as_basic_with_the_user_name_vnr()
    {
        var result = await this.VnrAsync(this.Admin((Variable: "VERSIONEER_FEED_TOKEN", Value: Token)), "import", "-p", "nuget/Acme.Internal", "--from", $"nuget-v3:{Registry}/nuget/v3/index.json");

        result.Code.Should().Be(0, result.Error);
        result.Error.Should().Contain($"Found 2 version(s) of Acme.Internal in nuget-v3:{Registry}/nuget/v3/index.json.");
        result.Out.Should().Contain("nuget/Acme.Internal: imported 2, already known 0, skipped 0.");
        this.feedRequests.Should().HaveCount(3).And.OnlyContain(x => x.Authorization == NuGetAuthorization);
        this.ShouldNotLeak(result);
    }

    [Test]
    [RequiresPostgres]
    public async Task Import_without_a_credential_fails_with_the_variables_to_set()
    {
        var npm = await this.VnrAsync(this.Admin(), "import", "-p", "semver/acme-internal", "--from", $"npm:{Registry}/npm", "--name", "@acme/internal");
        var nuget = await this.VnrAsync(this.Admin(), "import", "-p", "nuget/Acme.Internal", "--from", $"nuget-v3:{Registry}/nuget/v3/index.json");

        npm.Code.Should().Be(1);
        npm.Error.Trim().Should().Be(
            $"vnr: {Registry}/npm/@acme%2finternal answered 401 Unauthorized. The feed wants credentials: set VERSIONEER_FEED_TOKEN (a token, sent as bearer), or VERSIONEER_FEED_USERNAME and VERSIONEER_FEED_PASSWORD (sent as basic). They are sent to {Registry}/ only.");
        nuget.Code.Should().Be(1);
        nuget.Error.Should().Contain("The feed wants credentials: set VERSIONEER_FEED_TOKEN (a token or personal access token, sent as basic with the user name vnr)");
        this.feedRequests.Should().OnlyContain(x => x.Authorization == null);
        this.serverTraffic.Should().NotContain(x => x.Contains("versions:import", StringComparison.Ordinal), "nothing is imported");
    }

    [Test]
    [RequiresPostgres]
    public async Task Feed_credentials_are_set_listed_and_removed_on_a_real_server()
    {
        await using var withKey = await ServerInstance.StartAsync(
            this.database!.ConnectionString,
            false,
            "--Versioneer:Feeds:CredentialKey=" + Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
            "--Versioneer:Feeds:AllowedHosts:0=pkgs.example.com");
        var environment = this.Admin(("VERSIONEER_FEED_SECRET", Token));
        environment["VERSIONEER_SERVER"] = withKey.Client.BaseAddress!.ToString();

        var set = await this.VnrAsync(environment, "feed-credentials", "set", "--prefix", "https://pkgs.example.com/acme", "--scheme", "bearer");
        var list = await this.VnrAsync(environment, "feed-credentials", "list");
        var id = list.Out.Trim().Split(' ', 2)[0];
        var removed = await this.VnrAsync(environment, "feed-credentials", "remove", id);
        var again = await this.VnrAsync(environment, "feed-credentials", "remove", id);
        var empty = await this.VnrAsync(environment, "feed-credentials", "list");
        var disabled = await this.VnrAsync(this.Admin(("VERSIONEER_FEED_SECRET", Token)), "feed-credentials", "list");

        set.Code.Should().Be(0, set.Error);
        list.Code.Should().Be(0, list.Error);
        list.Out.Should().Contain("https://pkgs.example.com/acme/").And.Contain("bearer");
        long.TryParse(id, out _).Should().BeTrue(list.Out);
        removed.Code.Should().Be(0, removed.Error);
        again.Code.Should().Be(1);
        empty.Out.Should().NotContain("pkgs.example.com");
        disabled.Code.Should().Be(1);
        disabled.Error.Should().Contain("Versioneer:Feeds:CredentialKey");
        foreach (var result in new[] { set, list, removed, again, empty, disabled })
        {
            (result.Out + result.Error).Should().NotContain(Token);
        }
    }

    private void ShouldNotLeak((int Code, string Out, string Error) result)
    {
        var encoded = NuGetAuthorization["Basic ".Length..];
        (result.Out + result.Error).Should().NotContain(Token).And.NotContain(encoded);
        this.serverTraffic.Should().NotBeEmpty().And.NotContain(x => x.Contains(Token, StringComparison.Ordinal) || x.Contains(encoded, StringComparison.Ordinal), "the feed's credential never goes to the server");
    }

    private Dictionary<string, string?> Admin(params (string Variable, string Value)[] more)
    {
        var environment = new Dictionary<string, string?>
        {
            ["VERSIONEER_SERVER"] = this.Url,
            ["VERSIONEER_KEY_ID"] = "admin",
            ["VERSIONEER_PRIVATE_KEY"] = Path.Combine(this.Directory, "admin.pem"),
        };
        foreach (var (variable, value) in more)
        {
            environment[variable] = value;
        }

        return environment;
    }

    private async Task<(int Code, string Out, string Error)> VnrAsync(Dictionary<string, string?> environment, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var registry = new PrivateRegistry(this.feedRequests, this.serverTraffic);
        var context = new CommandContext
        {
            Out = output,
            Error = error,
            Environment = name => environment.GetValueOrDefault(name),
            WorkingDirectory = this.Directory,
            Handler = registry,
            Delay = (_, _) => Task.CompletedTask,
        };
        var code = await Program.RunAsync(args, context, CancellationToken.None);
        return (code, output.ToString(), error.ToString());
    }

    /// <summary>
    /// Answers requests to <c>private.test</c> like a private NuGet feed and npm registry: 401 without the expected
    /// Authorization header (Bearer for npm, Basic <c>vnr:token</c> for NuGet). Sends everything else on to the
    /// server, remembering each request's headers and body.
    /// </summary>
    private sealed class PrivateRegistry : DelegatingHandler
    {
        private readonly List<(Uri Uri, string? Authorization)> feedRequests;
        private readonly List<string> serverTraffic;

        public PrivateRegistry(List<(Uri Uri, string? Authorization)> feedRequests, List<string> serverTraffic)
            : base(new SocketsHttpHandler())
        {
            this.feedRequests = feedRequests;
            this.serverTraffic = serverTraffic;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var authorization = request.Headers.Authorization?.ToString();
            if (uri.Host != "private.test")
            {
                var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                this.serverTraffic.Add($"{request.Method} {uri} {request.Headers} {body}");
                return await base.SendAsync(request, cancellationToken);
            }

            this.feedRequests.Add((uri, authorization));
            var expected = uri.AbsolutePath.StartsWith("/npm/", StringComparison.Ordinal) ? "Bearer " + Token : NuGetAuthorization;
            var response = authorization != expected
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : Responses.TryGetValue(uri.AbsolutePath, out var json)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            response.RequestMessage = request;
            return response;
        }
    }
}
