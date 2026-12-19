// --------------------------------------------------------------------------------------------------------------------
// <copyright file="NextStageFileTests.cs" company="Sundews">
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
using Versioneer.Client.Runs;

/// <summary>
/// <c>vnr next --stage-file</c> (ADR 0019) against a fake server: the stage comes from the file <c>spt stage</c> wrote,
/// looked up in <c>versioneer.yml</c> by name, and only the result is sent, as with stage matching (plan §5.4).
/// </summary>
public sealed class NextStageFileTests
{
    private const string Server = "https://versioneer.test/";

    private const string Stages = """
        package: nuget/Acme.Tool
        stages:
          production: { match: "refs/heads/main" }
          dev: { match: "refs/heads/never-matches", prerelease: "u{DateTime}-{Stage}-{Postfix}", metadata: "from-yml" }
          integration: { match: "refs/heads/never-matches", prerelease: "u{DateTime}-{Stage}", prefix: "yml-prefix", postfix: "yml-postfix" }
        """;

    private string? directory;

    private string Directory => this.directory!;

    [Before(Test)]
    public void CreateDirectory() => this.directory = System.IO.Directory.CreateTempSubdirectory("vnr-stage-file-").FullName;

    [After(Test)]
    public void DeleteDirectory()
    {
        if (this.directory != null)
        {
            System.IO.Directory.Delete(this.directory, true);
            this.directory = null;
        }
    }

    [Test]
    public async Task The_configured_stage_named_like_the_version_stage_is_used_without_its_regex_and_with_the_files_postfix()
    {
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """
            {"schema":1,"stage":"development","versionStage":"dev","buildPromotion":"none","isStable":false,"prefix":"",
             "postfix":"login/form","feedSource":"https://dev.example.test/v3/index.json","additionalFeedSources":["https://other.example.test/"],
             "pushSource":"https://dev.example.test/push","symbolsPushSource":"","properties":{"Configuration":"Debug"},"futureField":{"x":1}}
            """);
        using var http = new FakeHttp();
        var (context, output, error) = this.Context(http, "refs/heads/main");

        var code = await NextCommand.RunAsync(context, Options("stage.json"), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        var body = http.Bodies.Should().ContainSingle().Which;
        body.Stage.Should().Be("dev", "the ref matches production, but the stage file decides");
        body.IsStable.Should().BeFalse();
        body.PrereleaseFormat.Should().Be("u{DateTime}-{Stage}-{Postfix}");
        body.Prefix.Should().BeNull();
        body.Postfix.Should().Be("login-form");
        body.Metadata.Should().Be("from-yml");
        output.ToString().Trim().Should().Be("1.2.3");
        error.ToString().Should().Contain("Stage: dev, from the stage file and versioneer.yml.");
    }

    [Test]
    public async Task Without_a_stage_named_like_the_version_stage_the_stage_name_is_looked_up()
    {
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """{"schema":1,"stage":"production","versionStage":"prod","buildPromotion":"none","isStable":true,"prefix":"","postfix":""}""");
        this.Write("empty-version-stage.json", """{"schema":1,"stage":"production","versionStage":"","isStable":true}""");
        using var http = new FakeHttp();
        var (context, _, error) = this.Context(http, "refs/heads/feature/x");

        var code = await NextCommand.RunAsync(context, Options("stage.json"), CancellationToken.None);
        var emptyCode = await NextCommand.RunAsync(context, Options("empty-version-stage.json"), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        emptyCode.Should().Be(0, error.ToString());
        http.Bodies.Should().HaveCount(2).And.OnlyContain(x => x.Stage == "production" && x.IsStable && x.PrereleaseFormat == null && x.Prefix == null && x.Postfix == null);
    }

    [Test]
    public async Task A_prefix_or_postfix_set_on_the_stage_wins_over_the_files()
    {
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """{"schema":1,"stage":"integration","versionStage":"ci","isStable":false,"prefix":"file/prefix","postfix":"file/postfix"}""");
        using var http = new FakeHttp();
        var (context, _, error) = this.Context(http, "refs/heads/main");

        var code = await NextCommand.RunAsync(context, Options("stage.json"), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        var body = http.Bodies.Should().ContainSingle().Which;
        body.Stage.Should().Be("integration");
        body.Prefix.Should().Be("yml-prefix");
        body.Postfix.Should().Be("yml-postfix");
    }

    [Test]
    public async Task A_build_spt_promotes_comes_as_its_production_stage_and_is_stable_through_the_configured_one()
    {
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """{"schema":1,"stage":"production","versionStage":"prod","buildPromotion":"promoted","isStable":true,"prefix":"","postfix":""}""");
        using var http = new FakeHttp();
        var (context, _, error) = this.Context(http, "refs/heads/feature/x");

        var code = await NextCommand.RunAsync(context, Options("stage.json"), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        http.Bodies.Should().ContainSingle().Which.Should().Match<NextVersionBody>(x => x.Stage == "production" && x.IsStable && x.PrereleaseFormat == null);
        error.ToString().Should().NotContain("wins");
    }

    [Test]
    [Arguments(
        """{"schema":1,"stage":"production","versionStage":"prod","buildPromotion":"promoted","isStable":true,"prefix":"","postfix":""}""",
        false,
        "spt selected production (prod) as a stable stage, but prod in versioneer.yml is a prerelease; versioneer.yml wins.")]
    [Arguments(
        """{"schema":1,"stage":"development","versionStage":"dev","buildPromotion":"none","isStable":false,"prefix":"","postfix":"x"}""",
        true,
        "spt selected development (dev) as a prerelease stage, but dev in versioneer.yml is stable; versioneer.yml wins.")]
    public async Task The_configured_stage_decides_stability_and_says_so_when_spt_disagrees(string stageFile, bool isStable, string message)
    {
        this.Write("versioneer.yml", """
            package: nuget/Acme.Tool
            stages:
              prod: { prerelease: "rc{DateTime}" }
              dev: { stable: true }
            """);
        this.Write("stage.json", stageFile);
        using var http = new FakeHttp();
        var (context, _, error) = this.Context(http, "refs/heads/main");

        var code = await NextCommand.RunAsync(context, Options("stage.json"), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        http.Bodies.Should().ContainSingle().Which.IsStable.Should().Be(isStable);
        error.ToString().Should().Contain(message);
    }

    [Test]
    public async Task Without_a_configured_stage_a_stable_stage_of_its_own_is_used_and_no_stages_are_needed()
    {
        this.Write("versioneer.yml", "package: nuget/Acme.Tool\n");
        this.Write("stage.json", """{"schema":1,"stage":"production","versionStage":"","buildPromotion":"none","isStable":true,"prefix":"","postfix":""}""");
        using var http = new FakeHttp();
        var (context, _, error) = this.Context(http, "refs/heads/anything");

        var code = await NextCommand.RunAsync(context, Options("stage.json"), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        var body = http.Bodies.Should().ContainSingle().Which;
        body.Should().BeEquivalentTo(new { Stage = "production", IsStable = true, PrereleaseFormat = (string?)null, Prefix = (string?)null, Postfix = (string?)null });
        error.ToString().Should().Contain("Stage: production, from the stage file (stable; not in versioneer.yml).").And.NotContain("No stages");
    }

    [Test]
    public async Task Without_a_configured_stage_a_prerelease_needs_a_format_and_the_overrides_apply_as_before()
    {
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """{"schema":1,"stage":"development","versionStage":"feature","isStable":false,"prefix":"","postfix":"login/form"}""");
        using var http = new FakeHttp();
        var (context, _, error) = this.Context(http, "refs/heads/main");

        var missing = () => NextCommand.RunAsync(context, Options("stage.json"), CancellationToken.None);
        await missing.Should().ThrowAsync<FormatException>().WithMessage("The stage 'feature' from the stage file builds a prerelease, but versioneer.yml has no stage named 'feature' or 'development' to take its prerelease format from. Add the stage with a prerelease format to versioneer.yml, or use --prerelease-format.");
        http.Bodies.Should().BeEmpty();

        var code = await NextCommand.RunAsync(
            context,
            Options("stage.json") with { PrereleaseFormat = "u{DateTime}-{Stage}-{Postfix}", Prefix = "pre/x", Metadata = "abc", MetadataFormat = "{Metadata}" },
            CancellationToken.None);

        code.Should().Be(0, error.ToString());
        http.Bodies.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Stage = "feature",
            IsStable = false,
            PrereleaseFormat = "u{DateTime}-{Stage}-{Postfix}",
            Prefix = "pre-x",
            Postfix = "login-form",
            Metadata = "abc",
            MetadataFormat = "{Metadata}",
        });
    }

    [Test]
    public async Task A_prerelease_format_override_makes_a_stable_stage_a_prerelease_as_before()
    {
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """{"schema":1,"stage":"production","versionStage":"","isStable":true}""");
        using var http = new FakeHttp();
        var (context, _, error) = this.Context(http, "refs/heads/main");

        var code = await NextCommand.RunAsync(context, Options("stage.json") with { PrereleaseFormat = "pre-{Stage}" }, CancellationToken.None);

        code.Should().Be(0, error.ToString());
        http.Bodies.Should().ContainSingle().Which.Should().Match<NextVersionBody>(x => x.Stage == "production" && !x.IsStable && x.PrereleaseFormat == "pre-{Stage}");
    }

    [Test]
    public async Task Without_a_configured_stage_a_prerelease_format_makes_isStable_unnecessary()
    {
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """{"schema":1,"stage":"unknown"}""");
        using var http = new FakeHttp();
        var (context, _, error) = this.Context(http, "refs/heads/main");

        var code = await NextCommand.RunAsync(context, Options("stage.json") with { PrereleaseFormat = "pre-{Stage}" }, CancellationToken.None);

        code.Should().Be(0, error.ToString());
        http.Bodies.Should().ContainSingle().Which.Should().Match<NextVersionBody>(x => x.Stage == "unknown" && !x.IsStable && x.PrereleaseFormat == "pre-{Stage}");
        error.ToString().Should().Contain("Stage: unknown, from the stage file (a prerelease, from --prerelease-format; not in versioneer.yml).");
    }

    [Test]
    [Arguments("")]
    [Arguments(" ")]
    public async Task A_blank_stage_or_ref_is_no_stage_or_ref_next_to_a_stage_file(string blank)
    {
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """{"schema":1,"stage":"production","versionStage":"prod","isStable":true}""");
        using var http = new FakeHttp();
        var (context, _, error) = this.Context(http, "refs/heads/main");

        var code = await NextCommand.RunAsync(context, Options("stage.json") with { Stage = blank, Ref = blank }, CancellationToken.None);

        code.Should().Be(0, error.ToString());
        http.Bodies.Should().ContainSingle().Which.Stage.Should().Be("production");
    }

    [Test]
    public async Task The_stage_files_hotfixBranch_is_read_and_is_false_when_absent()
    {
        var path = Path.Combine(this.Directory, "stage.json");
        this.Write("stage.json", """{"schema":1,"stage":"production","isStable":true,"prefix":"","postfix":"","hotfixBranch":true}""");
        var onHotfixBranch = await StageFile.ReadAsync(path, "stage.json", CancellationToken.None);
        this.Write("stage.json", """{"schema":1,"stage":"production","isStable":true,"prefix":"","postfix":""}""");
        var withoutField = await StageFile.ReadAsync(path, "stage.json", CancellationToken.None);

        onHotfixBranch.HotfixBranch.Should().BeTrue();
        onHotfixBranch.Schema.Should().Be(StageFile.CurrentSchema, "the field is optional, so the schema stays 1");
        withoutField.HotfixBranch.Should().BeFalse();
    }

    [Test]
    public async Task A_prerelease_off_a_hotfix_branch_or_with_hotfix_false_asks_the_server_nothing_about_hotfixes()
    {
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """{"schema":1,"stage":"development","versionStage":"dev","isStable":false,"prefix":"","postfix":"x"}""");
        this.Write("hotfix.json", """{"schema":1,"stage":"development","versionStage":"dev","isStable":false,"prefix":"","postfix":"x","hotfixBranch":true}""");
        using var http = new FakeHttp();
        var (context, _, error) = this.Context(http, "refs/heads/main");

        var ordinary = await NextCommand.RunAsync(context, Options("stage.json"), CancellationToken.None);
        var forcedOff = await NextCommand.RunAsync(context, Options("hotfix.json") with { Hotfix = "false" }, CancellationToken.None);

        ordinary.Should().Be(0, error.ToString());
        forcedOff.Should().Be(0, error.ToString());
        http.Bodies.Should().HaveCount(2).And.OnlyContain(x => x.HotfixBase == null && x.HotfixBaseCommit == null);
        error.ToString().Should().Contain("Not a hotfix branch (stage dev matched no Hotfix group), so not a hotfix.")
            .And.Contain("--hotfix false: an ordinary prerelease, without looking for releases on other histories.");
    }

    [Test]
    [Arguments("--stage")]
    [Arguments("--ref")]
    public async Task A_stage_file_excludes_stage_and_ref(string option)
    {
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """{"schema":1,"stage":"production","isStable":true}""");
        using var http = new FakeHttp();
        var (context, _, _) = this.Context(http, "refs/heads/main");
        var options = option == "--stage" ? Options("stage.json") with { Stage = "production" } : Options("stage.json") with { Ref = "refs/heads/main" };

        var action = () => NextCommand.RunAsync(context, options, CancellationToken.None);

        await action.Should().ThrowAsync<FormatException>().WithMessage($"--stage-file can't be combined with {option}: the stage file already holds the stage spt matched.");
        http.Bodies.Should().BeEmpty();
    }

    [Test]
    [Arguments("", null, "--stage-file needs the path of the file spt stage --stage-file wrote.")]
    [Arguments(" ", null, "--stage-file needs the path of the file spt stage --stage-file wrote.")]
    [Arguments("missing.json", null, "The stage file 'missing.json' doesn't exist. spt stage writes it with --stage-file <path>.")]
    [Arguments("stage.json", "not json", "The stage file 'stage.json' isn't a valid stage file: *")]
    [Arguments("stage.json", "null", "The stage file 'stage.json' isn't a valid stage file: it holds no JSON object.")]
    [Arguments("stage.json", """{"schema":1,"stage":"production","isStable":"yes"}""", "The stage file 'stage.json' isn't a valid stage file: *")]
    [Arguments("stage.json", """{"stage":"production","isStable":true}""", "The stage file 'stage.json' has no schema. vnr reads schema 1, written by spt stage --stage-file.")]
    [Arguments("stage.json", """{"schema":2,"stage":"production","isStable":true}""", "The stage file 'stage.json' has schema 2, but vnr reads schema 1. Use an spt and a vnr that match.")]
    [Arguments("stage.json", """{"schema":1,"stage":"","versionStage":"","isStable":true}""", "The stage file 'stage.json' names no stage: it needs stage or versionStage.")]
    [Arguments("stage.json", """{"schema":1,"stage":"unknown"}""", "The stage file 'stage.json' has no isStable, and versioneer.yml has no stage named 'unknown'.")]
    public async Task A_stage_file_that_cannot_be_used_is_explained(string file, string? content, string message)
    {
        this.Write("versioneer.yml", Stages);
        if (content != null)
        {
            this.Write(file, content);
        }

        using var http = new FakeHttp();
        var (context, _, _) = this.Context(http, "refs/heads/main");

        var action = () => NextCommand.RunAsync(context, Options(file), CancellationToken.None);

        await action.Should().ThrowAsync<FormatException>().WithMessage(message);
        http.Bodies.Should().BeEmpty();
    }

    private static NextOptions Options(string stageFile) => new(new ServerOptions(Server, "versioneer.yml"), StageFile: stageFile);

    private void Write(string name, string content) => File.WriteAllText(Path.Combine(this.Directory, name), content);

    private (CommandContext Context, StringWriter Output, StringWriter Error) Context(HttpMessageHandler handler, string gitRef)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GITHUB_ACTIONS"] = "true",
            ["GITHUB_REF"] = gitRef,
            ["GITHUB_RUN_ID"] = "1",
        };
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CommandContext
        {
            Out = output,
            Error = error,
            Environment = variables.GetValueOrDefault,
            WorkingDirectory = this.Directory,
            Handler = handler,
            Delay = (_, _) => Task.CompletedTask,
        };
        return (context, output, error);
    }

    /// <summary>Answers <c>versions:next</c> with 1.2.3 and remembers the bodies.</summary>
    private sealed class FakeHttp : HttpMessageHandler
    {
        public List<NextVersionBody> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri!.AbsolutePath.Should().Be("/v1/packages/nuget/Acme.Tool/versions:next");
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            this.Bodies.Add(JsonSerializer.Deserialize(body, ClientJsonContext.Default.NextVersionBody)!);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"version":"1.2.3","fullVersion":"1.2.3","scheme":"three-part","line":"1.2","currentLine":"1.2","allocated":true,"reused":false,"lineMoved":false}""", Encoding.UTF8, "application/json"),
                RequestMessage = request,
            };
        }
    }
}
