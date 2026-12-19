// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedCommandsTests.cs" company="Sundews">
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

/// <summary><c>vnr feeds</c> (ADR 0017) against a fake server, and <c>vnr status</c> for a version never seen.</summary>
public sealed class FeedCommandsTests
{
    private const string Server = "https://versioneer.test/";
    private const string NuGetOrg = "nuget-v3:https://api.nuget.org/v3/index.json";

    [Test]
    public async Task From_resolves_like_import_to_the_feed_ID_the_server_stores()
    {
        var nuget = FeedCommands.Resolve("nuget-v3", "nuget/Acme.Tool", null);
        var sameName = FeedCommands.Resolve(" nuget-v3 ", "nuget/Acme.Tool", "ACME.TOOL");
        var npm = FeedCommands.Resolve("npm:https://registry.example.test/npm", "semver/my-tool", "@acme/my-tool");
        var cargo = FeedCommands.Resolve("cargo-sparse:sparse+https://index.example.test", "semver/serde_json", null);

        FeedCommands.FeedId(nuget).Should().Be(NuGetOrg);
        FeedCommands.FeedId(sameName).Should().Be(NuGetOrg, "the package's own name isn't stored");
        FeedCommands.FeedId(npm).Should().Be("npm:https://registry.example.test/npm/#@acme/my-tool");
        FeedCommands.FeedId(cargo).Should().Be("cargo-sparse:https://index.example.test/");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Git_file_and_sources_that_do_not_fit_are_not_feeds()
    {
        var git = () => FeedCommands.Resolve("git:origin", "nuget/Acme.Tool", null);
        var file = () => FeedCommands.Resolve("file", "nuget/Acme.Tool", null);
        var mismatch = () => FeedCommands.Resolve("npm", "nuget/Acme.Tool", null);
        var notYet = () => FeedCommands.Resolve("maven:https://repo.example.test/", "nuget/Acme.Tool", null);
        var blankName = () => FeedCommands.Resolve("nuget-v3", "nuget/Acme.Tool", " ");

        git.Should().Throw<FormatException>().WithMessage("A git source isn't a feed: it can only be imported*");
        file.Should().Throw<FormatException>().WithMessage("A file source isn't a feed*");
        mismatch.Should().Throw<FormatException>().WithMessage("npm can't import into nuget/Acme.Tool*");
        notYet.Should().Throw<FormatException>().WithMessage("*maven feeds isn't supported yet*");
        blankName.Should().Throw<FormatException>().WithMessage("--name*");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Stages_are_distinct_and_none_means_every_stage()
    {
        var blank = () => FeedCommands.Stages(["production", " "]);

        FeedCommands.Stages(null).Should().BeNull();
        FeedCommands.Stages([]).Should().BeNull();
        FeedCommands.Stages([" production", "test", "production"]).Should().Equal("production", "test");
        blank.Should().Throw<FormatException>().WithMessage("--stage needs*");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Add_puts_the_whole_list_back_with_the_new_feed()
    {
        using var http = new FakeHttp(request => request.Method == HttpMethod.Get
            ? Json(HttpStatusCode.OK, """[{"type":"npm","url":"https://registry.npmjs.org/","name":"@acme/x","stages":["test"],"feed":"npm:https://registry.npmjs.org/#@acme/x"}]""")
            : Json(HttpStatusCode.OK, """[{"type":"cargo-sparse","url":"https://index.crates.io/","name":null,"stages":["production"],"feed":"cargo-sparse:https://index.crates.io/"},{"type":"npm","url":"https://registry.npmjs.org/","name":"@acme/x","stages":["test"],"feed":"npm:https://registry.npmjs.org/#@acme/x"}]"""));
        var (context, output, error) = Context(http);

        var code = await FeedCommands.AddAsync(context, new FeedOptions(new ServerOptions(Server), "cargo-sparse", "semver/x", Stages: ["production"]), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        http.Requests.Select(x => (x.Method, x.Uri.AbsolutePath)).Should().Equal((HttpMethod.Get, "/v1/packages/semver/x/feeds"), (HttpMethod.Put, "/v1/packages/semver/x/feeds"));
        http.Requests[1].Body.Should().Be("""{"feeds":[{"type":"npm","url":"https://registry.npmjs.org/","name":"@acme/x","stages":["test"]},{"type":"cargo-sparse","url":"https://index.crates.io/","stages":["production"]}]}""");
        error.ToString().Should().Contain("Added cargo-sparse:https://index.crates.io/ (stages production) for semver/x.");
        output.ToString().Should().Be(Lines("cargo-sparse:https://index.crates.io/  stages production", "npm:https://registry.npmjs.org/#@acme/x  stages test"));
    }

    [Test]
    public async Task Add_replaces_the_same_feed_and_creates_a_missing_package()
    {
        using var existing = new FakeHttp(request => request.Method == HttpMethod.Get
            ? Json(HttpStatusCode.OK, $$"""[{"type":"nuget-v3","url":"https://api.nuget.org/v3/index.json","name":null,"stages":["test"],"feed":"{{NuGetOrg}}"}]""")
            : Json(HttpStatusCode.OK, $$"""[{"type":"nuget-v3","url":"https://api.nuget.org/v3/index.json","name":null,"stages":null,"feed":"{{NuGetOrg}}"}]"""));
        using var missing = new FakeHttp(request => request.Method == HttpMethod.Get
            ? Json(HttpStatusCode.NotFound, """{"title":"Not found","status":404,"detail":"nuget/Acme.New doesn't exist.","code":"PackageNotFound"}""")
            : Json(HttpStatusCode.OK, $$"""[{"type":"nuget-v3","url":"https://api.nuget.org/v3/index.json","name":null,"stages":null,"feed":"{{NuGetOrg}}"}]"""));
        var (replaceContext, replaceOutput, replaceError) = Context(existing);
        var (createContext, _, createError) = Context(missing);

        var replaced = await FeedCommands.AddAsync(replaceContext, new FeedOptions(new ServerOptions(Server), "nuget-v3", "nuget/Acme.Tool", "acme.tool"), CancellationToken.None);
        var created = await FeedCommands.AddAsync(createContext, new FeedOptions(new ServerOptions(Server), "nuget-v3:https://api.nuget.org/v3/index.json", "nuget/Acme.New"), CancellationToken.None);

        replaced.Should().Be(0, replaceError.ToString());
        existing.Requests[1].Body.Should().Be("""{"feeds":[{"type":"nuget-v3","url":"https://api.nuget.org/v3/index.json"}]}""");
        replaceError.ToString().Should().Contain($"Replaced {NuGetOrg} (all stages) for nuget/Acme.Tool.");
        replaceOutput.ToString().Should().Be(Lines($"{NuGetOrg}  all stages"));
        created.Should().Be(0, createError.ToString());
        missing.Requests[1].Body.Should().Be("""{"feeds":[{"type":"nuget-v3","url":"https://api.nuget.org/v3/index.json"}]}""");
    }

    [Test]
    public async Task Remove_puts_back_the_others_and_a_feed_that_is_not_there_is_an_error()
    {
        using var http = new FakeHttp(request => request.Method == HttpMethod.Get
            ? Json(HttpStatusCode.OK, $$"""[{"type":"nuget-v3","url":"https://api.nuget.org/v3/index.json","name":null,"stages":null,"feed":"{{NuGetOrg}}"},{"type":"nuget-v3","url":"https://nuget.example.test/v3/index.json","name":null,"stages":["test"],"feed":"nuget-v3:https://nuget.example.test/v3/index.json"}]""")
            : Json(HttpStatusCode.OK, "[]"));
        var (context, output, error) = Context(http);

        var removed = await FeedCommands.RemoveAsync(context, new FeedOptions(new ServerOptions(Server), "nuget-v3:https://nuget.example.test/v3/index.json", "nuget/Acme.Tool"), CancellationToken.None);
        var putBody = http.Requests[1].Body;
        http.Requests.Clear();
        var absent = () => FeedCommands.RemoveAsync(context, new FeedOptions(new ServerOptions(Server), "nuget-v3:https://other.example.test/v3/index.json", "nuget/Acme.Tool"), CancellationToken.None);

        removed.Should().Be(0, error.ToString());
        putBody.Should().Be("""{"feeds":[{"type":"nuget-v3","url":"https://api.nuget.org/v3/index.json"}]}""");
        error.ToString().Should().Contain("Removed nuget-v3:https://nuget.example.test/v3/index.json from nuget/Acme.Tool.").And.Contain("nuget/Acme.Tool has no expected feeds.");
        output.ToString().Should().BeEmpty();
        await absent.Should().ThrowAsync<FormatException>().WithMessage($"nuget-v3:https://other.example.test/v3/index.json isn't an expected feed of nuget/Acme.Tool; it has {NuGetOrg}, nuget-v3:https://nuget.example.test/v3/index.json.");
        http.Requests.Should().ContainSingle("nothing is put back").Which.Method.Should().Be(HttpMethod.Get);
    }

    [Test]
    public async Task Sync_prints_each_feed_and_fails_only_when_no_feed_could_be_read()
    {
        const string Partly = """{"feeds":[{"feed":"npm:https://a.test/","found":true,"versions":3,"imported":1,"error":null},{"feed":"npm:https://b.test/","found":false,"versions":0,"imported":0,"error":null},{"feed":"npm:https://c.test/","found":false,"versions":0,"imported":0,"error":"c.test isn't on the allow-list."}],"seen":2}""";
        const string Failed = """{"feeds":[{"feed":"npm:https://c.test/","found":false,"versions":0,"imported":0,"error":"c.test answered 500."}],"seen":0}""";
        using var partly = new FakeHttp(_ => Json(HttpStatusCode.OK, Partly));
        using var failed = new FakeHttp(_ => Json(HttpStatusCode.OK, Failed));
        using var none = new FakeHttp(_ => Json(HttpStatusCode.OK, """{"feeds":[],"seen":0}"""));
        var (partlyContext, partlyOutput, _) = Context(partly);
        var (failedContext, failedOutput, failedError) = Context(failed);
        var (noneContext, noneOutput, noneError) = Context(none);

        var partlyCode = await FeedCommands.SyncAsync(partlyContext, new ServerOptions(Server), "semver/x", CancellationToken.None);
        var failedCode = await FeedCommands.SyncAsync(failedContext, new ServerOptions(Server), "semver/x", CancellationToken.None);
        var noneCode = await FeedCommands.SyncAsync(noneContext, new ServerOptions(Server), "semver/x", CancellationToken.None);

        partly.Requests.Should().ContainSingle().Which.Should().Be((HttpMethod.Post, new Uri("https://versioneer.test/v1/packages/semver/x/feeds:sync"), (string?)null));
        partlyCode.Should().Be(0);
        partlyOutput.ToString().Should().Be(Lines(
            "npm:https://a.test/: found, 3 version(s), 1 new",
            "npm:https://b.test/: doesn't have the package",
            "npm:https://c.test/: can't be read: c.test isn't on the allow-list.",
            "semver/x: 2 allocation(s) now seen."));
        failedCode.Should().Be(1);
        failedOutput.ToString().Should().Contain("npm:https://c.test/: can't be read: c.test answered 500.");
        failedError.ToString().Should().Contain("no expected feed of semver/x could be read");
        noneCode.Should().Be(0);
        noneOutput.ToString().Should().BeEmpty();
        noneError.ToString().Should().Contain("semver/x has no expected feeds");
    }

    [Test]
    public async Task Status_of_a_version_never_seen_exits_with_2_and_other_statuses_print_as_they_are()
    {
        using var http = new FakeHttp(request => request.RequestUri!.AbsolutePath.EndsWith("/9.9.9", StringComparison.Ordinal)
            ? Json(HttpStatusCode.NotFound, """{"title":"Not found","status":404,"detail":"9.9.9 was never seen.","code":"VersionNotFound"}""")
            : Json(HttpStatusCode.OK, """{"version":"1.0.0","status":"unknown","allocation":null,"feeds":[]}"""));
        var (context, output, _) = Context(http);

        var never = await VersionCommands.StatusAsync(context, new StatusOptions(new ServerOptions(Server), "9.9.9", "semver/x"), CancellationToken.None);
        var unknown = await VersionCommands.StatusAsync(context, new StatusOptions(new ServerOptions(Server), "1.0.0", "semver/x"), CancellationToken.None);

        never.Should().Be(VersionCommands.NotFound);
        unknown.Should().Be(0, "'unknown' is a status: on no feed that could be read");
        output.ToString().Should().Be(Lines("semver/x 9.9.9: not found (never allocated, imported or seen on a feed)", "semver/x 1.0.0: unknown"));
    }

    private static string Lines(params string[] lines) => string.Concat(lines.Select(x => x + Environment.NewLine));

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

        public List<(HttpMethod Method, Uri Uri, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            this.Requests.Add((request.Method, request.RequestUri!, body));
            var response = this.answer(request);
            response.RequestMessage = request;
            return response;
        }
    }
}
