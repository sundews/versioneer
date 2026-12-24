// --------------------------------------------------------------------------------------------------------------------
// <copyright file="StageResolverTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Client.Commands;
using Versioneer.Client.Runs;

/// <summary>
/// The stage of <c>vnr prepare</c> and <c>vnr conclude</c> (ADR 0019, ADR 0024): from the file <c>spt stage</c> wrote,
/// looked up in <c>versioneer.yml</c> by name, or from the git ref matched against the stages, or named with
/// <c>--stage</c>; <c>vnr conclude</c>'s prerelease options override it.
/// </summary>
public sealed class StageResolverTests
{
    private const string Server = "https://versioneer.test/";

    private const string Stages = """
        package: nuget/Acme.Tool
        stages:
          production: { match: "refs/heads/main" }
          dev: { match: "refs/heads/never-matches", prerelease: "u{DateTime}-{Stage}-{Postfix}", metadata: "from-yml" }
          integration: { match: "refs/heads/never-matches", prerelease: "u{DateTime}-{Stage}", prefix: "yml-prefix", postfix: "yml-postfix" }
        """;

    private const string MatchedStages = """
        package: nuget/Acme.Tool
        stages:
          production: { match: "refs/heads/main" }
          hotfix: { match: "refs/heads/(?<Hotfix>hotfix)/(?<Postfix>.+)" }
          development: { match: "refs/heads/feature/(?<Postfix>.+)", prerelease: "u{DateTime}-{Stage}-{Postfix}" }
        """;

    private static readonly StageOverrides NoOverrides = new();

    private string? directory;

    private string Directory => this.directory!;

    [Before(Test)]
    public void CreateDirectory() => this.directory = System.IO.Directory.CreateTempSubdirectory("vnr-stage-").FullName;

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

        var (stage, log) = await this.ResolveAsync("refs/heads/main", "stage.json");

        stage.Should().Be(new StageMatch("dev", false, "u{DateTime}-{Stage}-{Postfix}", null, "login-form", "from-yml", null), "the ref matches production, but the stage file decides");
        log.Should().Contain("Stage: dev, from the stage file and versioneer.yml.");
    }

    [Test]
    public async Task Without_a_stage_named_like_the_version_stage_the_stage_name_is_looked_up()
    {
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """{"schema":1,"stage":"production","versionStage":"prod","buildPromotion":"none","isStable":true,"prefix":"","postfix":""}""");
        this.Write("empty-version-stage.json", """{"schema":1,"stage":"production","versionStage":"","isStable":true}""");

        var (stage, _) = await this.ResolveAsync("refs/heads/feature/x", "stage.json");
        var (empty, _) = await this.ResolveAsync("refs/heads/feature/x", "empty-version-stage.json");

        stage.Should().Be(new StageMatch("production", true, null, null, null, null, null));
        empty.Should().Be(stage);
    }

    [Test]
    public async Task A_prefix_or_postfix_set_on_the_stage_wins_over_the_files()
    {
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """{"schema":1,"stage":"integration","versionStage":"ci","isStable":false,"prefix":"file/prefix","postfix":"file/postfix"}""");

        var (stage, _) = await this.ResolveAsync("refs/heads/main", "stage.json");

        stage.Should().Match<StageMatch>(x => x.Name == "integration" && x.Prefix == "yml-prefix" && x.Postfix == "yml-postfix");
    }

    [Test]
    public async Task A_build_spt_promotes_comes_as_its_production_stage_and_is_stable_through_the_configured_one()
    {
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """{"schema":1,"stage":"production","versionStage":"prod","buildPromotion":"promoted","isStable":true,"prefix":"","postfix":""}""");

        var (stage, log) = await this.ResolveAsync("refs/heads/feature/x", "stage.json");

        stage.Should().Match<StageMatch>(x => x.Name == "production" && x.IsStable && x.PrereleaseFormat == null);
        log.Should().NotContain("wins");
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

        var (stage, log) = await this.ResolveAsync("refs/heads/main", "stage.json");
        var (prepared, _) = await this.ResolveAsync("refs/heads/main", "stage.json", prepare: true);

        stage.IsStable.Should().Be(isStable);
        prepared.IsStable.Should().Be(isStable, "vnr prepare resolves the stage as vnr conclude does");
        log.Should().Contain(message);
    }

    [Test]
    public async Task Without_a_configured_stage_a_stable_stage_of_its_own_is_used_and_no_stages_are_needed()
    {
        this.Write("versioneer.yml", "package: nuget/Acme.Tool\n");
        this.Write("stage.json", """{"schema":1,"stage":"production","versionStage":"","buildPromotion":"none","isStable":true,"prefix":"","postfix":""}""");

        var (stage, log) = await this.ResolveAsync("refs/heads/anything", "stage.json");

        stage.Should().Be(new StageMatch("production", true, null, null, null, null, null));
        log.Should().Contain("Stage: production, from the stage file (stable; not in versioneer.yml).").And.NotContain("No stages");
    }

    [Test]
    public async Task Without_a_configured_stage_a_prerelease_needs_a_format_to_be_concluded_but_not_to_be_prepared()
    {
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """{"schema":1,"stage":"development","versionStage":"feature","isStable":false,"prefix":"","postfix":"login/form"}""");

        var missing = () => this.ResolveAsync("refs/heads/main", "stage.json");
        var (prepared, preparedLog) = await this.ResolveAsync("refs/heads/main", "stage.json", prepare: true);
        var (stage, _) = await this.ResolveAsync(
            "refs/heads/main",
            "stage.json",
            overrides: new StageOverrides("u{DateTime}-{Stage}-{Postfix}", "pre/x", null, "abc", "{Metadata}"));

        await missing.Should().ThrowAsync<FormatException>().WithMessage("The stage 'feature' from the stage file builds a prerelease, but versioneer.yml has no stage named 'feature' or 'development' to take its prerelease format from. Add the stage with a prerelease format to versioneer.yml, or use --prerelease-format.");
        prepared.Should().Be(new StageMatch("feature", false, null, null, "login-form", null, null), "vnr prepare only needs to know it is a prerelease");
        preparedLog.Should().Contain("Stage: feature, from the stage file (a prerelease; not in versioneer.yml).");
        stage.Should().Be(new StageMatch("feature", false, "u{DateTime}-{Stage}-{Postfix}", "pre-x", "login-form", "abc", "{Metadata}"));
    }

    [Test]
    public async Task A_prerelease_format_override_makes_a_stable_stage_a_prerelease()
    {
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """{"schema":1,"stage":"production","versionStage":"","isStable":true}""");

        var (stage, _) = await this.ResolveAsync("refs/heads/main", "stage.json", overrides: new StageOverrides("pre-{Stage}"));

        stage.Should().Match<StageMatch>(x => x.Name == "production" && !x.IsStable && x.PrereleaseFormat == "pre-{Stage}");
    }

    [Test]
    public async Task Without_a_configured_stage_a_prerelease_format_makes_isStable_unnecessary()
    {
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """{"schema":1,"stage":"unknown"}""");

        var (stage, log) = await this.ResolveAsync("refs/heads/main", "stage.json", overrides: new StageOverrides("pre-{Stage}"));

        stage.Should().Match<StageMatch>(x => x.Name == "unknown" && !x.IsStable && x.PrereleaseFormat == "pre-{Stage}");
        log.Should().Contain("Stage: unknown, from the stage file (a prerelease, from --prerelease-format; not in versioneer.yml).");
    }

    [Test]
    [Arguments("")]
    [Arguments(" ")]
    [Arguments("\"\"")]
    public async Task A_blank_stage_or_ref_is_no_stage_or_ref_next_to_a_stage_file(string blank)
    {
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """{"schema":1,"stage":"production","versionStage":"prod","isStable":true}""");

        var (stage, _) = await this.ResolveAsync("refs/heads/main", "stage.json", blank, blank);

        stage.Name.Should().Be("production");
    }

    [Test]
    public async Task The_stage_files_hotfixBranch_is_read_and_is_false_when_absent()
    {
        var path = Path.Combine(this.Directory, "stage.json");
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """{"schema":1,"stage":"production","isStable":true,"prefix":"","postfix":"","hotfixBranch":true}""");
        var onHotfixBranch = await StageFile.ReadAsync(path, "stage.json", CancellationToken.None);
        var (stage, _) = await this.ResolveAsync("refs/heads/main", "stage.json");
        this.Write("stage.json", """{"schema":1,"stage":"production","isStable":true,"prefix":"","postfix":""}""");
        var withoutField = await StageFile.ReadAsync(path, "stage.json", CancellationToken.None);

        onHotfixBranch.HotfixBranch.Should().BeTrue();
        onHotfixBranch.Schema.Should().Be(StageFile.CurrentSchema, "the field is optional, so the schema stays 1");
        stage.HotfixBranch.Should().BeTrue();
        withoutField.HotfixBranch.Should().BeFalse();
    }

    [Test]
    [Arguments("--stage")]
    [Arguments("--ref")]
    public async Task A_stage_file_excludes_stage_and_ref(string option)
    {
        this.Write("versioneer.yml", Stages);
        this.Write("stage.json", """{"schema":1,"stage":"production","isStable":true}""");

        var action = () => option == "--stage"
            ? this.ResolveAsync("refs/heads/main", "stage.json", stage: "production")
            : this.ResolveAsync("refs/heads/main", "stage.json", gitRef: "refs/heads/main");

        await action.Should().ThrowAsync<FormatException>().WithMessage($"--stage-file can't be combined with {option}: the stage file already holds the stage spt matched. Give either --stage-file, or --ref and --stage.");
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

        var concluded = () => this.ResolveAsync("refs/heads/main", file);
        var prepared = () => this.ResolveAsync("refs/heads/main", file, prepare: true);

        await concluded.Should().ThrowAsync<FormatException>().WithMessage(message);
        await prepared.Should().ThrowAsync<FormatException>().WithMessage(message);
    }

    [Test]
    [Arguments("refs/heads/main", null, "production", true, null, false)]
    [Arguments("refs/heads/feature/login/form", null, "development", false, "login-form", false)]
    [Arguments("refs/heads/hotfix/1.2", null, "hotfix", true, "1-2", true)]
    [Arguments("refs/heads/main", "refs/heads/feature/x", "development", false, "x", false)]
    public async Task Without_a_stage_file_the_ref_is_matched_against_the_stages_and_ref_replaces_the_CI_s(string ciRef, string? refOption, string name, bool isStable, string? postfix, bool hotfixBranch)
    {
        this.Write("versioneer.yml", MatchedStages);

        var (stage, _) = await this.ResolveAsync(ciRef, gitRef: refOption);
        var (prepared, _) = await this.ResolveAsync(ciRef, gitRef: refOption, prepare: true);

        stage.Should().Match<StageMatch>(x => x.Name == name && x.IsStable == isStable && x.Postfix == postfix && x.HotfixBranch == hotfixBranch);
        prepared.Should().Be(stage, "vnr prepare and vnr conclude resolve the stage alike");
    }

    [Test]
    public async Task A_named_stage_is_configured_built_in_none_or_one_of_its_own()
    {
        this.Write("versioneer.yml", MatchedStages);

        var (configured, _) = await this.ResolveAsync("refs/heads/feature/login", stage: "development");
        var (notMatching, _) = await this.ResolveAsync("refs/heads/main", stage: "development");
        var (none, _) = await this.ResolveAsync("refs/heads/main", stage: "none");
        var (upperCase, _) = await this.ResolveAsync("refs/heads/main", stage: "NONE");
        var (ownStable, _) = await this.ResolveAsync("refs/heads/main", stage: "nightly");
        var (ownPrerelease, _) = await this.ResolveAsync("refs/heads/main", stage: "nightly", overrides: new StageOverrides("n{DateTime}", null, "x/y"));

        configured.Should().Match<StageMatch>(x => x.Name == "development" && !x.IsStable && x.Postfix == "login", "a chosen stage takes its postfix from its regex when the ref matches");
        notMatching.Should().Match<StageMatch>(x => x.Name == "development" && !x.IsStable && x.Postfix == null);
        none.Should().Be(StageMatcher.None(null, null, false));
        upperCase.Should().Be(new StageMatch("NONE", true, null, null, null, null, null), "only lowercase none is the built-in stage");
        ownStable.Should().Be(new StageMatch("nightly", true, null, null, null, null, null));
        ownPrerelease.Should().Be(new StageMatch("nightly", false, "n{DateTime}", null, "x-y", null, null));
    }

    [Test]
    public async Task Without_stages_or_a_matching_stage_the_options_are_named()
    {
        this.Write("versioneer.yml", "package: nuget/Acme.Tool\n");
        var noStages = () => this.ResolveAsync("refs/heads/main");
        await noStages.Should().ThrowAsync<FormatException>().WithMessage("No stages: add stages to versioneer.yml, or use --stage or --stage-file.");

        this.Write("versioneer.yml", MatchedStages);
        var noMatch = () => this.ResolveAsync("refs/tags/v1");
        await noMatch.Should().ThrowAsync<FormatException>().WithMessage("No stage matches 'refs/tags/v1'. Stages: production, hotfix, development. Add a stage without 'match' as a fallback, or use --stage or --stage-file.");
    }

    [Test]
    public async Task Outside_CI_the_ref_is_git_s_current_branch_and_a_detached_HEAD_is_explained()
    {
        using var repositories = TestRepositories.Create("vnr-stage-git-");
        var repository = await repositories.InitAsync("repo");
        File.WriteAllText(Path.Combine(repository, "versioneer.yml"), MatchedStages);
        await repositories.CommitAsync(repository, "initial");
        await repositories.GitAsync(repository, "checkout", "-q", "-b", "feature/x");
        var context = new CommandContext
        {
            Out = TextWriter.Null,
            Error = TextWriter.Null,
            Environment = _ => null,
            WorkingDirectory = repository,
        };

        var source = await StageResolver.ReadAsync(context, null, null, null, CancellationToken.None);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));
        var stage = StageResolver.Resolve(session, source, NoOverrides);

        await repositories.GitAsync(repository, "checkout", "-q", "--detach");
        var detached = await StageResolver.ReadAsync(context, null, null, null, CancellationToken.None);
        using var detachedSession = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));
        var unknown = () => StageResolver.Resolve(detachedSession, detached, NoOverrides);

        source.Ref.Should().Be("refs/heads/feature/x");
        stage.Should().Match<StageMatch>(x => x.Name == "development" && !x.IsStable && x.Postfix == "x");
        detached.Ref.Should().BeNull();
        unknown.Should().Throw<FormatException>().WithMessage("The git ref is unknown, so no stage matches. Use --ref, --stage or --stage-file.");
    }

    private void Write(string name, string content) => File.WriteAllText(Path.Combine(this.Directory, name), content);

    /// <summary>Resolves the stage as <c>vnr conclude</c> does (or as <c>vnr prepare</c> does, with <paramref name="prepare"/>), in a GitHub job of the ref.</summary>
    private async Task<(StageMatch Stage, string Log)> ResolveAsync(string ciRef, string? stageFile = null, string? stage = null, string? gitRef = null, StageOverrides? overrides = null, bool prepare = false)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GITHUB_ACTIONS"] = "true",
            ["GITHUB_REF"] = ciRef,
            ["GITHUB_RUN_ID"] = "1",
        };
        var error = new StringWriter();
        var context = new CommandContext
        {
            Out = TextWriter.Null,
            Error = error,
            Environment = variables.GetValueOrDefault,
            WorkingDirectory = this.Directory,
        };
        var source = await StageResolver.ReadAsync(context, stageFile, stage, gitRef, CancellationToken.None);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));
        return (StageResolver.Resolve(session, source, prepare ? null : overrides ?? NoOverrides), error.ToString());
    }
}
