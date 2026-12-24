// --------------------------------------------------------------------------------------------------------------------
// <copyright file="RunTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Client.Configuration;
using Versioneer.Client.Runs;

/// <summary>Stage matching, bump detection and CI detection.</summary>
public sealed class RunTests
{
    private static readonly IReadOnlyList<StageConfig> PlanStages =
    [
        new("production", "refs/(heads/release/.+|tags/release)", null, null, null, null, null, null),
        new("integration", "refs/heads/(?:master|main).*", "u{DateTime}-{Stage}", null, null, null, null, null),
        new("development", "refs/heads/(?:develop.*|feature/(?<Postfix>.+)|bugfix/(?<Postfix>.+))", "u{DateTime}-{Stage}-{Postfix}", null, null, null, null, null),
    ];

    private static readonly BumpConfig Bumps = new(new Dictionary<string, string> { ["major"] = @"=>\s*major", ["minor"] = @"=>\s*minor" }, "VERSIONEER_BUMP");

    [Test]
    [Arguments("refs/heads/release/1.2", "production", true, null)]
    [Arguments("refs/tags/release", "production", true, null)]
    [Arguments("refs/heads/main", "integration", false, null)]
    [Arguments("refs/heads/feature/login/form", "development", false, "login-form")]
    [Arguments("refs/heads/bugfix/crash_on_start", "development", false, "crash-on-start")]
    public async Task Stages_match_in_order_like_spt(string gitRef, string stage, bool isStable, string? postfix)
    {
        var match = StageMatcher.Match(PlanStages, gitRef);

        match.Should().NotBeNull();
        match!.Name.Should().Be(stage);
        match.IsStable.Should().Be(isStable);
        match.Postfix.Should().Be(postfix);
        await Task.CompletedTask;
    }

    [Test]
    public async Task No_stage_matches_an_unknown_ref_unless_there_is_a_fallback()
    {
        StageMatcher.Match(PlanStages, "refs/heads/experiment").Should().BeNull();
        StageMatcher.Match(PlanStages, null).Should().BeNull();

        var withFallback = StageMatcher.Match([.. PlanStages, new StageConfig("local", null, "u{DateTime}-local", null, null, null, null, null)], "refs/heads/experiment");
        withFallback!.Name.Should().Be("local");
        withFallback.IsStable.Should().BeFalse();
        await Task.CompletedTask;
    }

    [Test]
    public async Task An_invalid_stage_regex_names_the_stage()
    {
        var match = () => StageMatcher.Match([new StageConfig("broken", "refs/(", null, null, null, null, null, null)], "refs/heads/main");

        match.Should().Throw<FormatException>().WithMessage("*Stage 'broken'*");
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("refs/heads/hotfix/crash", "production", true)]
    [Arguments("refs/heads/release/1.3", "production", false)]
    [Arguments("refs/tags/release", "production", false)]
    [Arguments("refs/heads/fix/crash", "production", true)]
    [Arguments("refs/heads/main", "development", false)]
    public async Task The_Hotfix_group_of_a_stage_pattern_marks_its_hotfix_branches_even_with_an_empty_capture(string gitRef, string stage, bool hotfixBranch)
    {
        StageConfig[] stages =
        [
            new("production", @"refs/(heads/release/.+|tags/release|heads/(?<Hotfix>hotfix/.+)|heads/fix/(?<Hotfix>))", null, null, null, null, null, null),
            new("development", "refs/heads/(?<Postfix>.+)", "u{DateTime}-{Stage}", null, null, null, null, null),
        ];

        var match = StageMatcher.Match(stages, gitRef);

        match!.Name.Should().Be(stage);
        match.HotfixBranch.Should().Be(hotfixBranch);
        StageMatcher.Create(stages[0], null, null).HotfixBranch.Should().BeFalse("without a match or a stage file, no build is on a hotfix branch");
        StageMatcher.Create(stages[0], null, null, true).HotfixBranch.Should().BeTrue("spt's stage file says so");
        await Task.CompletedTask;
    }

    [Test]
    [Arguments(null, null, null, null)]
    [Arguments("major", null, "Fix => minor", "major")]
    [Arguments("none", "major", "=> major", null)]
    [Arguments(null, "Minor", "=> major", "minor")]
    [Arguments(null, " ", "Release => major", "major")]
    [Arguments(null, null, "Add feature =>minor", "minor")]
    [Arguments(null, null, "=> minor and => major", "major")]
    [Arguments(null, null, "Just a fix", null)]
    public async Task The_bump_comes_from_the_option_then_the_input_then_the_commit_message(string? option, string? input, string? message, string? expected)
    {
        var environment = new Dictionary<string, string?> { ["VERSIONEER_BUMP"] = input };

        var bump = BumpDetector.Detect(option, Bumps, x => environment.GetValueOrDefault(x), message);

        bump?.Bump.Should().Be(expected);
        (bump == null).Should().Be(expected == null);
        await Task.CompletedTask;
    }

    [Test]
    public async Task An_unknown_bump_is_rejected_with_its_source()
    {
        var detect = () => BumpDetector.Detect(null, Bumps, x => x == "VERSIONEER_BUMP" ? "huge" : null, null);

        detect.Should().Throw<FormatException>().WithMessage("*$VERSIONEER_BUMP*'huge'*");
        await Task.CompletedTask;
    }

    [Test]
    public async Task CI_systems_are_detected_from_their_variables()
    {
        CiRun.Detect(Env(("GITHUB_ACTIONS", "true"), ("GITHUB_REF", "refs/heads/main"), ("GITHUB_RUN_ID", "42")))
            .Should().Be(new CiRun("github", "refs/heads/main", "42", null));
        CiRun.Detect(Env(("GITLAB_CI", "true"), ("CI_COMMIT_TAG", "v1.2.3"), ("CI_PIPELINE_ID", "7"), ("CI_COMMIT_MESSAGE", "=> major")))
            .Should().Be(new CiRun("gitlab", "refs/tags/v1.2.3", "7", "=> major"));
        CiRun.Detect(Env(("TF_BUILD", "True"), ("BUILD_SOURCEBRANCH", "refs/heads/release/2.0"), ("BUILD_BUILDID", "9")))
            .Should().Be(new CiRun("azure-pipelines", "refs/heads/release/2.0", "9", null));
        CiRun.Detect(Env(("JENKINS_URL", "https://jenkins"), ("GIT_BRANCH", "origin/main"), ("BUILD_TAG", "jenkins-app-5")))
            .Should().Be(new CiRun("jenkins", "refs/heads/main", "jenkins-app-5", null, Host: "jenkins"));
        CiRun.Detect(Env(("CI", "1")))!.Provider.Should().Be("ci");
        CiRun.Detect(Env()).Should().BeNull();
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("GITHUB_ACTIONS", "GITHUB_SHA")]
    [Arguments("GITLAB_CI", "CI_COMMIT_SHA")]
    [Arguments("TF_BUILD", "BUILD_SOURCEVERSION")]
    [Arguments("BUILDKITE", "BUILDKITE_COMMIT")]
    [Arguments("CIRCLECI", "CIRCLE_SHA1")]
    [Arguments("JENKINS_URL", "GIT_COMMIT")]
    [Arguments("CI", "GIT_COMMIT")]
    public async Task The_commit_comes_from_the_CI_systems_variable(string system, string variable)
    {
        const string Commit = "0123456789abcdef0123456789abcdef01234567";

        CiRun.Detect(Env((system, "true"), (variable, Commit)))!.Commit.Should().Be(Commit);
        CiRun.Detect(Env((system, "true")))!.Commit.Should().BeNull();
        await Task.CompletedTask;
    }

    private static Func<string, string?> Env(params (string Name, string Value)[] variables)
    {
        var values = new Dictionary<string, string>();
        foreach (var (name, value) in variables)
        {
            values[name] = value;
        }

        return name => values.GetValueOrDefault(name);
    }
}
