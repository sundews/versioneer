// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TrustPolicyMatchTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Development.Tests;

using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Domain.Trust;

/// <summary>Trust policy matching (plan §7.1): globs, repositories, refs, workflows and environments.</summary>
public sealed class TrustPolicyMatchTests
{
    [Test]
    [Arguments("refs/heads/release/*", "refs/heads/release/2.0", false, true)]
    [Arguments("refs/heads/release/*", "refs/heads/release/2.0/hotfix", false, true)]
    [Arguments("refs/heads/release/*", "refs/heads/release", false, false)]
    [Arguments("refs/tags/v*.*", "refs/tags/v1.2", false, true)]
    [Arguments("refs/tags/v*.*", "refs/tags/v12", false, false)]
    [Arguments("*", "", false, true)]
    [Arguments("a*b*c", "aXbYbZc", false, true)]
    [Arguments("Sundews/*", "sundews/Sundew.Base", true, true)]
    [Arguments("Sundews/*", "sundews/Sundew.Base", false, false)]
    [Arguments("main", "main", false, true)]
    [Arguments("main", "mainline", false, false)]
    public void Globs_match_any_characters_for_a_star(string pattern, string value, bool ignoreCase, bool expected)
    {
        Glob.IsMatch(pattern, value, ignoreCase).Should().Be(expected);
    }

    [Test]
    [Arguments("", "'repository' is required, e.g. sundews/Sundew.Packaging or sundews/*.")]
    [Arguments("*", "'*': a '*' may only follow a fixed owner, e.g. sundews/*.")]
    [Arguments("sun*/tools", "'sun*/tools': a '*' may only follow a fixed owner, e.g. sundews/*.")]
    public void A_repository_needs_a_fixed_owner(string repository, string expected)
    {
        TrustPolicyMatch.TryCreate(repository, null, null, null, out _, out var error).Should().BeFalse();
        error.Should().Be(expected);
    }

    [Test]
    public void Empty_lists_are_rejected_and_missing_lists_match_anything()
    {
        TrustPolicyMatch.TryCreate("acme/tool", [], null, null, out _, out var error).Should().BeFalse();
        error.Should().Be("'workflow' needs at least one non-empty entry, or leave it out to match any.");
        TrustPolicyMatch.TryCreate("acme/tool", null, null, null, out var any, out _).Should().BeTrue();
        any!.Matches(Identity()).Should().BeTrue();
    }

    [Test]
    [Arguments("sundews/*", "sundews")]
    [Arguments("sundews/Sundew.Base", "sundews")]
    [Arguments("group/subgroup/project", "group/subgroup")]
    [Arguments("group/sub*", "group")]
    [Arguments("0f1e2d3c-app", null)]
    public void The_owner_is_the_path_before_the_last_fixed_segment(string repository, string? owner)
    {
        TrustPolicyMatch.TryCreate(repository, null, null, null, out var match, out _).Should().BeTrue();
        match!.Owner.Should().Be(owner);
    }

    [Test]
    public void Every_given_list_must_match()
    {
        TrustPolicyMatch.TryCreate("acme/*", [".github/workflows/release.yml"], ["refs/heads/release/*", "refs/tags/*"], ["production"], out var match, out _).Should().BeTrue();

        match!.Matches(Identity()).Should().BeTrue();
        match.Matches(Identity() with { Repository = "ACME/Tool" }).Should().BeTrue();
        match.Matches(Identity() with { Environment = "Production" }).Should().BeTrue();
        match.Matches(Identity() with { Repository = "other/Tool" }).Should().BeFalse();
        match.Matches(Identity() with { Ref = "refs/heads/main" }).Should().BeFalse();
        match.Matches(Identity() with { Workflow = ".github/workflows/ci.yml" }).Should().BeFalse();
        match.Matches(Identity() with { Environment = null }).Should().BeFalse();
        match.Matches(Identity() with { Ref = null }).Should().BeFalse();
    }

    private static WorkloadIdentity Identity() => new(
        "github",
        "repo:acme/Tool:environment:production",
        "acme/Tool",
        "501",
        "acme",
        "77",
        "refs/heads/release/2.0",
        ".github/workflows/release.yml",
        "production",
        "1001");
}
