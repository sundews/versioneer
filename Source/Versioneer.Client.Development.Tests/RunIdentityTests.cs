// --------------------------------------------------------------------------------------------------------------------
// <copyright file="RunIdentityTests.cs" company="Sundews">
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
using Versioneer.Client.Runs;

/// <summary>The run identity written into pending markers: from each CI system's variables, or from <c>--run</c> and <c>--run-attempt</c>.</summary>
public sealed class RunIdentityTests
{
    private static readonly Dictionary<string, ((string Name, string Value)[] Variables, string Run, int? Attempt)> ByProvider = new()
    {
        ["GitHub"] = ([("GITHUB_ACTIONS", "true"), ("GITHUB_SERVER_URL", "https://github.com"), ("GITHUB_REPOSITORY", "owner/repo"), ("GITHUB_RUN_ID", "123"), ("GITHUB_RUN_ATTEMPT", "2")], "github.com/owner/repo/123", 2),
        ["GitHub Enterprise with a port"] = ([("GITHUB_ACTIONS", "true"), ("GITHUB_SERVER_URL", "https://GHE.example.com:8443/"), ("GITHUB_REPOSITORY", "owner/repo"), ("GITHUB_RUN_ID", "5")], "ghe.example.com:8443/owner/repo/5", null),
        ["GitLab"] = ([("GITLAB_CI", "true"), ("CI_SERVER_HOST", "gitlab.example.com"), ("CI_PROJECT_PATH", "group/sub/project"), ("CI_PIPELINE_ID", "77")], "gitlab.example.com/group/sub/project/77", null),
        ["Azure Pipelines"] = ([("TF_BUILD", "True"), ("SYSTEM_COLLECTIONURI", "https://dev.azure.com/org/"), ("SYSTEM_TEAMPROJECT", "Project"), ("BUILD_REPOSITORY_NAME", "Repo"), ("BUILD_BUILDID", "9"), ("SYSTEM_JOBATTEMPT", "3")], "dev.azure.com/org/Project/Repo/9", 3),
        ["Buildkite"] = ([("BUILDKITE", "true"), ("BUILDKITE_ORGANIZATION_SLUG", "acme"), ("BUILDKITE_PIPELINE_SLUG", "tool"), ("BUILDKITE_BUILD_ID", "0190-ab"), ("BUILDKITE_RETRY_COUNT", "0")], "buildkite.com/acme/tool/0190-ab", 1),
        ["CircleCI"] = ([("CIRCLECI", "true"), ("CIRCLE_PROJECT_USERNAME", "acme"), ("CIRCLE_PROJECT_REPONAME", "tool"), ("CIRCLE_WORKFLOW_ID", "wf-1")], "circleci.com/acme/tool/wf-1", null),
        ["Jenkins"] = ([("JENKINS_URL", "https://jenkins.example.com/"), ("JOB_NAME", "folder/My Job"), ("BUILD_TAG", "jenkins-folder-My Job-12")], "jenkins.example.com/folder/My Job/jenkins-folder-My Job-12", null),
    };

    public static IEnumerable<string> Providers() => ByProvider.Keys;

    [Test]
    [MethodDataSource(nameof(Providers))]
    public async Task Each_CI_system_names_its_host_repository_run_and_attempt(string provider)
    {
        var (variables, run, attempt) = ByProvider[provider];

        RunIdentity.Resolve(CiRun.Detect(Env(variables)), null, null).Should().Be(new RunIdentity(run, attempt));
        await Task.CompletedTask;
    }

    [Test]
    public async Task Buildkite_counts_retries_from_0_and_bad_attempts_are_no_attempt()
    {
        CiRun.Detect(Env(("BUILDKITE", "true"), ("BUILDKITE_RETRY_COUNT", "2")))!.Attempt.Should().Be(3);
        CiRun.Detect(Env(("GITHUB_ACTIONS", "true"), ("GITHUB_RUN_ATTEMPT", "0")))!.Attempt.Should().BeNull();
        CiRun.Detect(Env(("GITHUB_ACTIONS", "true"), ("GITHUB_RUN_ATTEMPT", "-1")))!.Attempt.Should().BeNull();
        CiRun.Detect(Env(("TF_BUILD", "true"), ("SYSTEM_JOBATTEMPT", "x")))!.Attempt.Should().BeNull();
        await Task.CompletedTask;
    }

    [Test]
    public async Task Without_host_repository_or_run_ID_there_is_no_identity()
    {
        RunIdentity.Resolve(null, null, null).Should().BeNull("outside CI");
        RunIdentity.Resolve(CiRun.Detect(Env(("CI", "true"))), null, " ").Should().BeNull("a generic CI system names no run");
        RunIdentity.Resolve(CiRun.Detect(Env(("GITHUB_ACTIONS", "true"), ("GITHUB_REPOSITORY", "owner/repo"), ("GITHUB_RUN_ID", "1"))), null, null)
            .Should().BeNull("GITHUB_SERVER_URL is missing");
        RunIdentity.Resolve(CiRun.Detect(Env(("GITLAB_CI", "true"), ("CI_SERVER_HOST", "gitlab.com"), ("CI_PROJECT_PATH", "a/b"))), null, null)
            .Should().BeNull("CI_PIPELINE_ID is missing");
        await Task.CompletedTask;
    }

    [Test]
    public async Task The_options_win_over_the_CI_system()
    {
        var ci = CiRun.Detect(Env(("GITHUB_ACTIONS", "true"), ("GITHUB_SERVER_URL", "https://github.com"), ("GITHUB_REPOSITORY", "owner/repo"), ("GITHUB_RUN_ID", "123"), ("GITHUB_RUN_ATTEMPT", "2")));

        RunIdentity.Resolve(ci, " example.com/team/app/77 ", "5").Should().Be(new RunIdentity("example.com/team/app/77", 5));
        RunIdentity.Resolve(ci, "example.com/team/app/77", null).Should().Be(new RunIdentity("example.com/team/app/77", 2), "the CI system's attempt still counts");
        RunIdentity.Resolve(ci, null, "4").Should().Be(new RunIdentity("github.com/owner/repo/123", 4));
        RunIdentity.Resolve(null, "jenkins.example.com/app/12", null).Should().Be(new RunIdentity("jenkins.example.com/app/12", null));
        await Task.CompletedTask;
    }

    [Test]
    [Arguments(null, "0", "--run-attempt '0' isn't a positive whole number*")]
    [Arguments(null, "two", "--run-attempt 'two' isn't a positive whole number*")]
    [Arguments(null, "1.5", "--run-attempt '1.5' isn't a positive whole number*")]
    [Arguments("a/b/c", "-1", "--run-attempt '-1' isn't a positive whole number*")]
    [Arguments("example.com/app", null, "--run 'example.com/app' isn't <host>/<repository>/<run id>*")]
    [Arguments("example.com//app/1", null, "--run 'example.com//app/1' isn't*")]
    [Arguments("example.com/app/", null, "--run 'example.com/app/' isn't*")]
    public async Task Bad_options_are_explained(string? run, string? attempt, string message)
    {
        var resolve = () => RunIdentity.Resolve(null, run, attempt);

        resolve.Should().Throw<FormatException>().WithMessage(message);
        await Task.CompletedTask;
    }

    [Test]
    public async Task An_attempt_without_a_run_is_refused()
    {
        var resolve = () => RunIdentity.Resolve(CiRun.Detect(Env(("CI", "true"))), null, "2");

        resolve.Should().Throw<FormatException>().WithMessage("--run-attempt needs a run*");
        await Task.CompletedTask;
    }

    [Test]
    public async Task The_same_run_is_compared_ordinally_whatever_the_attempt()
    {
        var identity = new RunIdentity("github.com/owner/repo/123", 2);

        identity.SameRun("github.com/owner/repo/123").Should().BeTrue();
        identity.SameRun("github.com/Owner/repo/123").Should().BeFalse();
        identity.SameRun(null).Should().BeFalse();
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
