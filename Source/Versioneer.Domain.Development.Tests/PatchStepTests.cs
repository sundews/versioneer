// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PatchStepTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Development.Tests;

using System;
using System.Linq;
using AwesomeAssertions;
using NuGet.Versioning;
using TUnit.Core;
using Versioneer.Domain.Versioning;

/// <summary>
/// Patch steps (ADR 0023): the boundary, the room of a release, and the counting of <see cref="VersionCalculator"/>
/// with a step. The rules with leases and hotfixes are cases in <c>Spec/bump-vectors.json</c> (<c>patch-step/*</c>).
/// </summary>
public class PatchStepTests
{
    private static readonly DateTime BuildDateTime = new(2026, 12, 19, 10, 20, 30, DateTimeKind.Utc);

    [Test]
    [Arguments(0, 1, 1)]
    [Arguments(7, 1, 8)]
    [Arguments(0, 10, 10)]
    [Arguments(7, 10, 10)]
    [Arguments(10, 10, 20)]
    [Arguments(11, 10, 20)]
    [Arguments(19, 10, 20)]
    [Arguments(0, 100, 100)]
    [Arguments(150, 100, 200)]
    public void Boundary_is_the_next_multiple_of_the_step(int patch, int step, int expected) =>
        PatchSteps.Boundary(patch, step).Should().Be(expected);

    [Test]
    [Arguments("1.3.11", "1.3.10", 10, true)]
    [Arguments("1.3.19", "1.3.10", 10, true)]
    [Arguments("1.3.20", "1.3.10", 10, false)]
    [Arguments("1.3.10", "1.3.10", 10, false)]
    [Arguments("1.4.11", "1.3.10", 10, false)]
    [Arguments("1.3.12", "1.3.11", 10, true)]
    [Arguments("1.3.11", "1.3.10", 1, false)]
    [Arguments("2.0.99", "2.0.0", 100, true)]
    public void Room_holds_the_patches_between_a_release_and_the_next_boundary(string version, string release, int step, bool expected) =>
        PatchSteps.IsInRoom(NuGetVersion.Parse(version), NuGetVersion.Parse(release), step).Should().Be(expected);

    [Test]
    [Arguments("1.3.18", 10, false)]
    [Arguments("1.3.19", 10, true)]
    [Arguments("1.3.10", 1, true)]
    [Arguments("2.0.98", 100, false)]
    [Arguments("2.0.99", 100, true)]
    public void Room_is_full_when_the_next_patch_is_the_boundary(string release, int step, bool expected) =>
        PatchSteps.IsRoomFull(NuGetVersion.Parse(release), step).Should().Be(expected);

    [Test]
    public void Only_three_part_counts_with_the_step()
    {
        PatchSteps.For(VersioningScheme.ThreePart, 10).Should().Be(10);
        PatchSteps.For(null, 10).Should().Be(10);
        PatchSteps.For(VersioningScheme.FourPart, 10).Should().Be(1);
        PatchSteps.For(VersioningScheme.Parse("calendar:YYYY.MM.N"), 10).Should().Be(1);
    }

    [Test]
    [Arguments(1, true)]
    [Arguments(10, true)]
    [Arguments(100, true)]
    [Arguments(0, false)]
    [Arguments(2, false)]
    [Arguments(50, false)]
    [Arguments(1000, false)]
    [Arguments(-10, false)]
    public void Steps_are_1_10_or_100(int step, bool expected) => PatchSteps.IsValid(step).Should().Be(expected);

    [Test]
    [Arguments(new string[0], "1.3", 10, "1.3.0")]
    [Arguments(new[] { "1.3.0" }, "1.3", 10, "1.3.10")]
    [Arguments(new[] { "1.3.0", "1.3.10", "1.3.11" }, "1.3", 10, "1.3.20")]
    [Arguments(new[] { "1.3.7" }, "1.3", 10, "1.3.10")]
    [Arguments(new[] { "1.3.0", "1.3.20-beta" }, "1.3", 10, "1.3.10")]
    [Arguments(new[] { "1.3.0", "1.4.10" }, "1.3", 10, "1.3.10")]
    [Arguments(new[] { "2.0.0" }, "2.0", 100, "2.0.100")]
    [Arguments(new[] { "2.0.0", "2.0.5" }, "2.0", 100, "2.0.100")]
    [Arguments(new[] { "0.4.0" }, "0.4", 10, "0.4.10")]
    [Arguments(new[] { "1.3.0", "1.3.10", "1.3.11" }, "1.3", 1, "1.3.12")]
    public void Automatic_latest_patch_counts_to_the_boundary_after_the_latest(string[] known, string baseVersion, int step, string expected)
    {
        var input = new VersionInput(VersioningMode.AutomaticLatestPatch, NuGetVersion.Parse(baseVersion), true, "production");

        var version = VersionCalculator.Calculate(input, known.Select(NuGetVersion.Parse).ToList(), BuildDateTime, step);

        version.ToNormalizedString().Should().Be(expected);
    }

    [Test]
    public void A_prerelease_previews_the_next_ordinary_patch()
    {
        var input = new VersionInput(VersioningMode.AutomaticLatestPatch, NuGetVersion.Parse("1.3"), false, "dev");

        var version = VersionCalculator.Calculate(input, [NuGetVersion.Parse("1.3.10")], BuildDateTime, 10);

        version.ToNormalizedString().Should().Be("1.3.20-u20261219-102030-dev");
    }

    [Test]
    public void Other_modes_ignore_the_step()
    {
        var known = new[] { NuGetVersion.Parse("1.2.3.4") };
        var revision = new VersionInput(VersioningMode.AutomaticLatestRevision, NuGetVersion.Parse("1.2.3"), true, "production");
        var always = new VersionInput(VersioningMode.AlwaysIncrementPatch, NuGetVersion.Parse("1.2.3"), true, "production");

        VersionCalculator.Calculate(revision, known, BuildDateTime, 10).ToNormalizedString().Should().Be("1.2.3.5");
        VersionCalculator.Calculate(always, known, BuildDateTime, 10).ToNormalizedString().Should().Be("1.2.4");
    }

    [Test]
    [Arguments(0)]
    [Arguments(5)]
    [Arguments(1000)]
    public void Steps_other_than_1_10_and_100_are_rejected(int step)
    {
        var input = new VersionInput(VersioningMode.AutomaticLatestPatch, NuGetVersion.Parse("1.3"), true, "production");

        var act = () => VersionCalculator.Calculate(input, [], BuildDateTime, step);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
