// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedImportTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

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
using Versioneer.Client.Api;
using Versioneer.Client.Commands;
using Versioneer.Client.Import;
using Versioneer.Feeds;

/// <summary><c>vnr import</c> from feeds (ADR 0016): which feed and name, what is sent, and <c>--fetch-on-server</c>.</summary>
public sealed class FeedImportTests
{
    private const string Server = "https://versioneer.test/";

    [Test]
    public async Task Feed_URLs_default_to_the_public_registry_and_drop_sparse()
    {
        var nuget = FeedImport.Resolve("nuget-v3", string.Empty, "nuget/Acme.Tool", null);
        var npm = FeedImport.Resolve("npm", "http://localhost:4873", "semver/left-pad", null);
        var cargo = FeedImport.Resolve("cargo-sparse", "sparse+https://index.example.test/", "semver/serde_json", null);
        var crates = FeedImport.Resolve("cargo-sparse", string.Empty, "semver/serde", null);

        nuget.Url.Should().Be(new Uri("https://api.nuget.org/v3/index.json"));
        nuget.Name.Should().Be("Acme.Tool");
        nuget.ImportSource.Should().Be(new ImportSource("nuget-v3", "https://api.nuget.org/v3/index.json", null));
        npm.ImportSource.Should().Be(new ImportSource("npm", "http://localhost:4873/", null));
        npm.Name.Should().Be("left-pad");
        cargo.Url.Should().Be(new Uri("https://index.example.test/"));
        cargo.ImportSource.Url.Should().Be("https://index.example.test/");
        cargo.Name.Should().Be("serde_json");
        crates.ImportSource.Url.Should().Be("https://index.crates.io/");
        var ftp = () => FeedImport.Resolve("npm", "ftp://registry.example.test", "semver/x", null);
        ftp.Should().Throw<FormatException>().WithMessage("*isn't a npm feed URL*");
        var relative = () => FeedImport.Resolve("nuget-v3", "v3/index.json", "nuget/X", null);
        relative.Should().Throw<FormatException>().WithMessage("*absolute https URL*");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Names_default_to_the_package_and_are_sent_only_when_given()
    {
        var scoped = FeedImport.Resolve("npm", string.Empty, "semver/my-tool", "@acme/my-tool");
        var blank = () => FeedImport.Resolve("npm", string.Empty, "semver/my-tool", "  ");
        var dots = () => FeedImport.Resolve("npm", string.Empty, "semver/my-tool", "..");

        scoped.Name.Should().Be("@acme/my-tool");
        scoped.ImportSource.Should().Be(new ImportSource("npm", "https://registry.npmjs.org/", "@acme/my-tool"));
        blank.Should().Throw<FormatException>().WithMessage("--name*");
        dots.Should().Throw<FormatException>().WithMessage("--name '..'*");
        await Task.CompletedTask;
    }

    [Test]
    public async Task A_source_that_does_not_fit_the_ecosystem_is_explained()
    {
        var nugetForSemver = () => FeedImport.Resolve("nuget-v3", string.Empty, "semver/x", null);
        var npmForNuGet = () => FeedImport.Resolve("npm", string.Empty, "nuget/Acme.Tool", null);
        var noSource = () => FeedImport.Resolve("cargo-sparse", string.Empty, "pypi/requests", null);

        nugetForSemver.Should().Throw<FormatException>().WithMessage("nuget-v3 can't import into semver/x: it reads nuget packages. For semver packages, use npm, cargo-sparse, git:<remote> or file:<path>.");
        npmForNuGet.Should().Throw<FormatException>().WithMessage("npm can't import into nuget/Acme.Tool*For nuget packages, use nuget-v3*");
        noSource.Should().Throw<FormatException>().WithMessage("*No feed source reads pypi packages yet*");
        await Task.CompletedTask;
    }

    [Test]
    public async Task States_and_UTC_publish_times_are_sent_only_when_the_feed_knows_them()
    {
        var published = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.FromHours(2));
        FeedVersion[] versions =
        [
            new("1.0.0", FeedVersionState.Listed, published),
            new("1.0.1", FeedVersionState.Unlisted, null),
            new("1.0.2", FeedVersionState.Unpublished, published),
            new("1.0.3", FeedVersionState.Yanked, null),
        ];
        var known = new FeedReadResult("nuget-v3", new Uri("https://registry.test/v3/index.json"), "Acme.Tool", true, versions, []);

        var imported = FeedImport.ToImported(known);
        var unknown = FeedImport.ToImported(known with { StatesKnown = false });

        imported.Should().Equal(
            new ImportedVersion("1.0.0", "listed", new DateTime(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc)),
            new ImportedVersion("1.0.1", "unlisted", null),
            new ImportedVersion("1.0.2", "unpublished", new DateTime(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc)),
            new ImportedVersion("1.0.3", "yanked", null));
        imported[0].PublishedAt!.Value.Kind.Should().Be(DateTimeKind.Utc);
        unknown.Should().Equal(new ImportedVersion("1.0.0"), new ImportedVersion("1.0.1"), new ImportedVersion("1.0.2"), new ImportedVersion("1.0.3"));
        imported.Select(FeedImport.Describe).Should().Equal("1.0.0 published 2026-11-28T10:00:00Z", "1.0.1 (unlisted)", "1.0.2 (unpublished) published 2026-11-28T10:00:00Z", "1.0.3 (yanked)");
        var json = JsonSerializer.Serialize(new ImportBody(new ImportSource("nuget-v3", "https://registry.test/v3/index.json", null), [imported[0], unknown[1]]), ClientJsonContext.Default.ImportBody);
        json.Should().Contain("""{"version":"1.0.0","state":"listed","publishedAt":"2026-11-28T10:00:00Z"}""").And.Contain("""{"version":"1.0.1"}""");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Fetch_on_server_sends_the_source_without_versions_and_prints_the_server_warnings()
    {
        using var http = new FakeHttp(request => request.RequestUri!.AbsolutePath.EndsWith("/versions:import", StringComparison.Ordinal)
            ? Json(HttpStatusCode.OK, """{"imported":2,"alreadyKnown":1,"skipped":[],"line":null,"suggestedScheme":"three-part","warnings":["The registration can't be read."]}""")
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var (context, output, error) = Context(http);

        var code = await ImportCommand.RunAsync(context, new ImportOptions(new ServerOptions(Server), "npm:https://registry.example.test/npm/", "semver/my-tool", Name: "@acme/my-tool", FetchOnServer: true), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        http.Requests.Should().ContainSingle();
        http.Requests[0].Uri.Should().Be(new Uri("https://versioneer.test/v1/packages/semver/my-tool/versions:import"));
        using var body = JsonDocument.Parse(http.Requests[0].Body!);
        body.RootElement.TryGetProperty("versions", out _).Should().BeFalse();
        body.RootElement.GetProperty("source").GetRawText().Should().Be("""{"type":"npm","url":"https://registry.example.test/npm/","name":"@acme/my-tool"}""");
        output.ToString().Should().Contain("semver/my-tool: imported 2, already known 1, skipped 0.");
        error.ToString().Should().Contain("vnr: warning: The registration can't be read.");
    }

    [Test]
    public async Task Fetch_on_server_answers_not_found_with_exit_code_2()
    {
        using var http = new FakeHttp(_ => Json(HttpStatusCode.NotFound, """{"title":"Not found","status":404,"detail":"registry.npmjs.org doesn't know nothing-here.","code":"FeedPackageNotFound"}"""));
        var (context, _, error) = Context(http);

        var code = await ImportCommand.RunAsync(context, new ImportOptions(new ServerOptions(Server), "npm", "semver/nothing-here", FetchOnServer: true), CancellationToken.None);

        code.Should().Be(VersionCommands.NotFound);
        error.ToString().Should().Contain("nothing-here isn't on npm:https://registry.npmjs.org/");
    }

    [Test]
    public async Task Fetch_on_server_and_names_need_a_feed()
    {
        using var http = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var (context, _, _) = Context(http);

        var file = () => ImportCommand.RunAsync(context, new ImportOptions(new ServerOptions(Server), "file:versions.txt", "nuget/Acme.Tool", FetchOnServer: true), CancellationToken.None);
        var dryRun = () => ImportCommand.RunAsync(context, new ImportOptions(new ServerOptions(Server), "nuget-v3", "nuget/Acme.Tool", DryRun: true, FetchOnServer: true), CancellationToken.None);
        var name = () => ImportCommand.RunAsync(context, new ImportOptions(new ServerOptions(Server), "git:", "nuget/Acme.Tool", Name: "Other"), CancellationToken.None);

        await file.Should().ThrowAsync<FormatException>().WithMessage("--fetch-on-server is for feeds*");
        await dryRun.Should().ThrowAsync<FormatException>().WithMessage("--fetch-on-server and --dry-run can't be combined*");
        await name.Should().ThrowAsync<FormatException>().WithMessage("--name is the package's name in a feed*");
        http.Requests.Should().BeEmpty();
    }

    [Test]
    public async Task A_package_the_feed_does_not_know_exits_with_2_and_sends_nothing()
    {
        using var http = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var (context, output, error) = Context(http);

        var code = await ImportCommand.RunAsync(context, new ImportOptions(new ServerOptions(Server), "npm:https://registry.test", "semver/nothing-here"), CancellationToken.None);

        code.Should().Be(VersionCommands.NotFound);
        output.ToString().Should().BeEmpty();
        error.ToString().Should().Contain("nothing-here isn't on npm:https://registry.test/; nothing to import.");
        http.Requests.Should().ContainSingle().Which.Uri.Should().Be(new Uri("https://registry.test/nothing-here"));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (CommandContext Context, StringWriter Output, StringWriter Error) Context(HttpMessageHandler handler)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CommandContext
        {
            Out = output,
            Error = error,
            Environment = _ => null,
            WorkingDirectory = Path.GetTempPath(),
            Handler = handler,
            Delay = (_, _) => Task.CompletedTask,
        };
        return (context, output, error);
    }

    /// <summary>Answers every request, and remembers them with their bodies.</summary>
    private sealed class FakeHttp : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> answer;

        public FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> answer)
        {
            this.answer = answer;
        }

        public List<(Uri Uri, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            this.Requests.Add((request.RequestUri!, body));
            var response = this.answer(request);
            response.RequestMessage = request;
            return response;
        }
    }
}
