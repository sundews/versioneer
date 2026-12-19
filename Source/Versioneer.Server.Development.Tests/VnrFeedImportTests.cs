// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VnrFeedImportTests.cs" company="Sundews">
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
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Cli;
using Versioneer.Client.Commands;
using Versioneer.Development.Testing;

/// <summary>
/// <c>vnr import</c> from feeds (ADR 0016) against a real server: <c>vnr</c> reads a fake NuGet v3 and npm registry
/// (<c>registry.test</c>, answered by the HTTP handler) and uploads the versions with their states.
/// </summary>
public sealed class VnrFeedImportTests
{
    private const string Registry = "https://registry.test";

    private static readonly Dictionary<string, string> Responses = new(StringComparer.Ordinal)
    {
        ["/v3/index.json"] = $$"""
            {
              "version": "3.0.0",
              "resources": [
                { "@id": "{{Registry}}/v3/flat/", "@type": "PackageBaseAddress/3.0.0" },
                { "@id": "{{Registry}}/v3/registration/", "@type": "RegistrationsBaseUrl/3.6.0" }
              ]
            }
            """,
        ["/v3/flat/acme.tool/index.json"] = """{ "versions": ["1.0.0", "1.1.0", "1.2.0-beta.1", "2.0.0"] }""",
        ["/v3/registration/acme.tool/index.json"] = $$"""
            {
              "count": 2,
              "items": [
                {
                  "@id": "{{Registry}}/v3/registration/acme.tool/page1.json",
                  "items": [
                    { "catalogEntry": { "version": "1.0.0", "listed": true, "published": "2026-01-10T08:00:00Z" } },
                    { "catalogEntry": { "version": "1.1.0", "listed": false, "published": "1900-01-01T00:00:00Z" } }
                  ]
                },
                { "@id": "{{Registry}}/v3/registration/acme.tool/page2.json" }
              ]
            }
            """,
        ["/v3/registration/acme.tool/page2.json"] = """
            {
              "items": [
                { "catalogEntry": { "version": "1.2.0-beta.1", "published": "2026-03-01T09:30:00Z" } },
                { "catalogEntry": { "version": "2.0.0", "listed": true, "published": "2026-04-01T12:00:00Z" } }
              ]
            }
            """,
        ["/npm/@acme%2fcli"] = """
            {
              "name": "@acme/cli",
              "versions": { "1.0.0": {}, "1.1.0": {} },
              "time": {
                "created": "2026-01-01T00:00:00.000Z",
                "modified": "2026-02-01T00:00:00.000Z",
                "1.0.0": "2026-01-01T00:00:00.000Z",
                "1.0.1": "2026-01-15T00:00:00.000Z",
                "1.1.0": "2026-02-01T00:00:00.000Z"
              }
            }
            """,
    };

    private readonly List<string> importBodies = [];
    private ScratchDatabase? database;
    private ServerInstance? server;
    private string? directory;

    private ServerInstance Server => this.server!;

    private string Directory => this.directory!;

    private string Url => this.Server.Client.BaseAddress!.ToString();

    [Before(Test)]
    public async Task InitializeAsync()
    {
        this.directory = System.IO.Directory.CreateTempSubdirectory("vnr-feeds-").FullName;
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
    public async Task Import_reads_NuGet_and_npm_feeds_with_their_states()
    {
        var nuget = await this.VnrAsync(this.Admin(), "import", "-p", "nuget/Acme.Tool", "--from", $"nuget-v3:{Registry}/v3/index.json");
        var nugetBodies = this.importBodies.ToList();
        var again = await this.VnrAsync(this.Admin(), "import", "-p", "nuget/Acme.Tool", "--from", $"nuget-v3:{Registry}/v3/index.json");
        this.importBodies.Clear();
        var npm = await this.VnrAsync(this.Admin(), "import", "-p", "semver/acme-cli", "--from", $"npm:{Registry}/npm", "--name", "@acme/cli");
        var dryRun = await this.VnrAsync([], "import", "-p", "nuget/Acme.Tool", "--from", $"nuget-v3:{Registry}/v3/index.json", "--dry-run");

        nuget.Code.Should().Be(0, nuget.Error);
        nuget.Error.Should().Contain($"Found 4 version(s) of Acme.Tool in nuget-v3:{Registry}/v3/index.json.");
        nuget.Out.Should().Contain("nuget/Acme.Tool: imported 4, already known 0, skipped 0.").And.Contain("Suggested scheme: three-part");
        using (var body = JsonDocument.Parse(nugetBodies.Single()))
        {
            body.RootElement.GetProperty("source").GetRawText().Should().Be($$"""{"type":"nuget-v3","url":"{{Registry}}/v3/index.json"}""");
            body.RootElement.GetProperty("versions").GetRawText().Should().Be("""
                [{"version":"2.0.0","state":"listed","publishedAt":"2026-04-01T12:00:00Z"},{"version":"1.2.0-beta.1","state":"listed","publishedAt":"2026-03-01T09:30:00Z"},{"version":"1.1.0","state":"unlisted"},{"version":"1.0.0","state":"listed","publishedAt":"2026-01-10T08:00:00Z"}]
                """);
        }

        again.Code.Should().Be(0, again.Error);
        again.Out.Should().Contain("nuget/Acme.Tool: imported 0, already known 4, skipped 0.");
        npm.Code.Should().Be(0, npm.Error);
        npm.Error.Should().Contain($"Found 3 version(s) of @acme/cli in npm:{Registry}/npm/.");
        npm.Out.Should().Contain("semver/acme-cli: imported 3, already known 0, skipped 0.");
        using (var body = JsonDocument.Parse(this.importBodies.Single()))
        {
            body.RootElement.GetProperty("source").GetRawText().Should().Be($$"""{"type":"npm","url":"{{Registry}}/npm/","name":"@acme/cli"}""");
            body.RootElement.GetProperty("versions").GetRawText().Should().Contain("""{"version":"1.0.1","state":"unpublished","publishedAt":"2026-01-15T00:00:00Z"}""");
        }

        dryRun.Code.Should().Be(0, dryRun.Error);
        dryRun.Out.Should().Be(string.Join(
            string.Empty,
            "1.0.0 published 2026-01-10T08:00:00Z",
            Environment.NewLine,
            "1.1.0 (unlisted)",
            Environment.NewLine,
            "1.2.0-beta.1 published 2026-03-01T09:30:00Z",
            Environment.NewLine,
            "2.0.0 published 2026-04-01T12:00:00Z",
            Environment.NewLine));
        dryRun.Error.Should().Contain("nothing was sent");
    }

    [Test]
    [RequiresPostgres]
    public async Task Unknown_packages_broken_feeds_and_mismatched_sources_are_explained()
    {
        var unknown = await this.VnrAsync(this.Admin(), "import", "-p", "semver/nothing-here", "--from", $"npm:{Registry}/npm");
        var broken = await this.VnrAsync(this.Admin(), "import", "-p", "semver/acme-cli", "--from", $"npm:{Registry}/broken");
        var mismatch = await this.VnrAsync(this.Admin(), "import", "-p", "semver/acme-cli", "--from", "nuget-v3");
        var notYet = await this.VnrAsync(this.Admin(), "import", "-p", "semver/acme-cli", "--from", "maven:https://repo.example.test/");

        unknown.Code.Should().Be(VersionCommands.NotFound);
        unknown.Error.Should().Contain($"nothing-here isn't on npm:{Registry}/npm/; nothing to import.");
        broken.Code.Should().Be(1);
        broken.Error.Trim().Should().Be($"vnr: {Registry}/broken/acme-cli answered 500 Internal Server Error.");
        mismatch.Code.Should().Be(1);
        mismatch.Error.Should().Contain("vnr: nuget-v3 can't import into semver/acme-cli");
        notYet.Code.Should().Be(1);
        notYet.Error.Should().Contain("maven feeds isn't supported yet");
        this.importBodies.Should().BeEmpty();
    }

    private Dictionary<string, string?> Admin() => new()
    {
        ["VERSIONEER_SERVER"] = this.Url,
        ["VERSIONEER_KEY_ID"] = "admin",
        ["VERSIONEER_PRIVATE_KEY"] = Path.Combine(this.Directory, "admin.pem"),
    };

    private async Task<(int Code, string Out, string Error)> VnrAsync(Dictionary<string, string?> environment, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var registry = new FakeRegistry(this.importBodies);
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

    /// <summary>Answers requests to <c>registry.test</c> like NuGet and npm registries; sends everything else on, remembering import bodies.</summary>
    private sealed class FakeRegistry : DelegatingHandler
    {
        private readonly List<string> importBodies;

        public FakeRegistry(List<string> importBodies)
            : base(new SocketsHttpHandler())
        {
            this.importBodies = importBodies;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host != "registry.test")
            {
                if (request.Content != null && uri.AbsolutePath.EndsWith("/versions:import", StringComparison.Ordinal))
                {
                    this.importBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
                }

                return await base.SendAsync(request, cancellationToken);
            }

            var response = uri.AbsolutePath.StartsWith("/broken/", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : Responses.TryGetValue(uri.AbsolutePath, out var json)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            response.RequestMessage = request;
            return response;
        }
    }
}
