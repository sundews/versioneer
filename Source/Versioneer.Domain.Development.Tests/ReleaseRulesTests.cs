// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseRulesTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Development.Tests;

using System.Linq;
using AwesomeAssertions;
using NuGet.Versioning;
using TUnit.Core;
using Versioneer.Domain.Versioning;

/// <summary>The pure release rules (<see cref="ReleaseRules"/>) over lists of taken versions.</summary>
public class ReleaseRulesTests
{
    private const string Subject = "nuget/Test.Package";

    [Test]
    public void In_order_ignores_the_bases_room_prereleases_and_other_lines()
    {
        var act = () => ReleaseRules.CheckInOrder(Subject, new Line(1, 3, null), V("1.3.10"), 10, Vs("1.3.0", "1.3.10", "1.3.11", "1.3.19", "1.3.30-beta", "1.4.0", "2.0.0"));

        act.Should().NotThrow();
    }

    [Test]
    public void In_order_refuses_a_version_above_the_base_outside_its_room()
    {
        var act = () => ReleaseRules.CheckInOrder(Subject, new Line(1, 3, null), V("1.3.10"), 10, Vs("1.3.11", "1.3.20"));

        act.Should().Throw<VersioningException>()
            .Which.Should().Match<VersioningException>(x => x.Error == VersioningError.OutOfOrder
                && x.Message.StartsWith("nuget/Test.Package has 1.3.20 in line 1.3, above the release base 1.3.10: another history continued that line"));
    }

    [Test]
    public void In_order_with_step_1_counts_every_patch_above_the_base()
    {
        var act = () => ReleaseRules.CheckInOrder(Subject, new Line(1, 3, null), V("1.3.10"), 1, Vs("1.3.11"));

        act.Should().Throw<VersioningException>().Which.Error.Should().Be(VersioningError.OutOfOrder);
    }

    [Test]
    public void Hotfix_with_step_1_is_refused_with_the_remedy()
    {
        var act = () => ReleaseRules.CheckHotfix(Subject, VersioningScheme.ThreePart, 1, V("1.3.10"), Bump.None, ReleaseRemedies.Client);

        act.Should().Throw<VersioningException>()
            .Which.Should().Match<VersioningException>(x => x.Error == VersioningError.HotfixNotAllowed
                && x.Message.EndsWith("Release an ordinary patch from main, or set patchStep in versioneer.yml to 10 or 100."));
    }

    [Test]
    [Arguments(Bump.Minor)]
    [Arguments(Bump.Major)]
    public void Hotfix_with_a_new_line_is_refused(Bump bump)
    {
        var act = () => ReleaseRules.CheckHotfix(Subject, VersioningScheme.ThreePart, 10, V("1.3.10"), bump, ReleaseRemedies.Client);

        act.Should().Throw<VersioningException>()
            .Which.Should().Match<VersioningException>(x => x.Error == VersioningError.HotfixNotAllowed && x.Message.StartsWith("A hotfix can only be a patch"));
    }

    [Test]
    public void Hotfix_patch_is_allowed()
    {
        var act = () => ReleaseRules.CheckHotfix(Subject, VersioningScheme.ThreePart, 10, V("1.3.10"), Bump.None, ReleaseRemedies.Client);

        act.Should().NotThrow();
    }

    [Test]
    public void Hotfix_on_a_date_line_is_refused()
    {
        var calendar = () => ReleaseRules.CheckHotfixLine(Subject, VersioningScheme.Parse("calendar:YYYY.MM.N"));
        var fourPart = () => ReleaseRules.CheckHotfixLine(Subject, VersioningScheme.FourPart);

        calendar.Should().Throw<VersioningException>().Which.Error.Should().Be(VersioningError.HotfixNotAllowed);
        fourPart.Should().NotThrow();
    }

    [Test]
    public void Full_room_is_refused()
    {
        var act = () => ReleaseRules.CheckHotfixRoom(Subject, V("1.3.19"), 10, false, [], ReleaseRemedies.Client);

        act.Should().Throw<VersioningException>()
            .Which.Should().Match<VersioningException>(x => x.Error == VersioningError.HotfixRoomFull
                && x.Message.EndsWith("If this build is main, merge the history that released above 1.3.19, or build it with --hotfix false (vnr prepare and vnr conclude) and bump to a new line."));
    }

    [Test]
    public void Taken_room_is_refused_and_prereleases_in_it_are_ignored()
    {
        var free = () => ReleaseRules.CheckHotfixRoom(Subject, V("1.3.10"), 10, true, Vs("1.3.10", "1.3.11-beta", "1.3.20", "1.4.11"), ReleaseRemedies.Client);
        var taken = () => ReleaseRules.CheckHotfixRoom(Subject, V("1.3.10"), 10, true, Vs("1.3.12", "1.3.11", "1.3.11"), ReleaseRemedies.Client);

        free.Should().NotThrow();
        taken.Should().Throw<VersioningException>()
            .Which.Should().Match<VersioningException>(x => x.Error == VersioningError.HotfixRoomTaken
                && x.Message.StartsWith("nuget/Test.Package has 1.3.11, 1.3.12 in the room of 1.3.10 (1.3.11 to 1.3.19)")
                && x.Message.EndsWith("If this build isn't a hotfix, build it with --hotfix false."));
    }

    [Test]
    public void Hotfix_preview_needs_three_part_and_room()
    {
        var fourPart = () => ReleaseRules.CheckHotfixPreview(Subject, VersioningScheme.FourPart, 1, V("1.3.10"), null, Bump.None, [], ReleaseRemedies.Client);
        var step1 = () => ReleaseRules.CheckHotfixPreview(Subject, VersioningScheme.ThreePart, 1, V("1.3.10"), null, Bump.None, [], ReleaseRemedies.Client);

        fourPart.Should().Throw<VersioningException>().Which.Error.Should().Be(VersioningError.HotfixNotAllowed);
        step1.Should().Throw<VersioningException>()
            .Which.Message.Should().EndWith("Build the prerelease with --hotfix false, or set patchStep in versioneer.yml to 10 or 100.");
    }

    [Test]
    public void Hotfix_preview_with_a_new_line_is_an_ordinary_preview()
    {
        ReleaseRules.CheckHotfixPreview(Subject, VersioningScheme.ThreePart, 10, V("1.3.10"), null, Bump.Minor, Vs("1.3.11"), ReleaseRemedies.Client).Should().BeFalse();
        ReleaseRules.CheckHotfixPreview(Subject, VersioningScheme.ThreePart, 10, V("1.3.10"), V("1.4.0"), Bump.None, Vs("1.3.11"), ReleaseRemedies.Client).Should().BeFalse();
        ReleaseRules.CheckHotfixPreview(Subject, VersioningScheme.ThreePart, 10, V("1.3.10"), V("1.3.0"), Bump.None, Vs("1.3.20"), ReleaseRemedies.Client).Should().BeTrue();
    }

    [Test]
    public void Hotfix_preview_checks_the_room()
    {
        var act = () => ReleaseRules.CheckHotfixPreview(Subject, VersioningScheme.ThreePart, 10, V("1.3.10"), null, Bump.None, Vs("1.3.11"), ReleaseRemedies.Client);

        act.Should().Throw<VersioningException>().Which.Error.Should().Be(VersioningError.HotfixRoomTaken);
    }

    [Test]
    public void No_release_on_the_history_is_refused_with_the_remedy_when_releases_exist()
    {
        var act = () => ReleaseRules.CheckNoRelease(Subject, true, ReleaseRemedies.Client.NoRelease);
        var none = () => ReleaseRules.CheckNoRelease(Subject, false, ReleaseRemedies.Client.NoRelease);

        act.Should().Throw<VersioningException>()
            .Which.Should().Match<VersioningException>(x => x.Error == VersioningError.OutOfOrder
                && x.Message == "nuget/Test.Package has releases but none is in this commit's history: release tags or markers exist on other histories; build from a commit that contains one, or fetch them.");
        none.Should().NotThrow();
    }

    [Test]
    public void Full_room_names_the_ways_out_of_a_stable_build_and_of_a_preview()
    {
        var stable = () => ReleaseRules.CheckHotfixRoom(Subject, V("1.3.19"), 10, false, [], ReleaseRemedies.Client);
        var preview = () => ReleaseRules.CheckHotfixRoom(Subject, V("1.3.19"), 10, true, [], ReleaseRemedies.Client);

        stable.Should().Throw<VersioningException>()
            .Which.Should().Match<VersioningException>(x => x.Error == VersioningError.HotfixRoomFull
                && x.Message.EndsWith("If this build is main, merge the history that released above 1.3.19, or build it with --hotfix false (vnr prepare and vnr conclude) and bump to a new line."));
        preview.Should().Throw<VersioningException>()
            .Which.Message.Should().EndWith("If this build isn't a hotfix, build it with --hotfix false.");
    }

    private static NuGetVersion V(string value) => NuGetVersion.Parse(value);

    private static NuGetVersion[] Vs(params string[] values) => [.. values.Select(V)];
}
