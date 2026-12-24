// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseNumberingTests.cs" company="Sundews">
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
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Versioning;

/// <summary>vnr's numbering from a release base and the taken versions, without server state (<see cref="ReleaseNumbering"/>).</summary>
public class ReleaseNumberingTests
{
    private static readonly DateTime Now = new(2026, 12, 26, 10, 20, 30, DateTimeKind.Utc);

    [Test]
    public void Three_part_with_step_10_counts_in_steps_and_a_hotfix_takes_the_next_patch()
    {
        var input = Input(VersioningScheme.ThreePart, 10, "1.3.10", Taken("1.3.0", "1.3.10"));

        Next(input).Should().Be("1.3.20");
        Next(input with { Hotfix = true }).Should().Be("1.3.11");
        ReleaseNumbering.Next(input with { Hotfix = true }).Should().Match<ReleaseNumberingResult>(x => x.Hotfix && !x.Forced && x.Line == new Line(1, 3, null));
    }

    [Test]
    public void Patch_on_three_part_is_none_with_and_without_a_release_base()
    {
        Next(Input(VersioningScheme.ThreePart, 1, "1.3.4", Taken("1.3.4")) with { Bump = Bump.Patch }).Should().Be("1.3.5");
        Next(Input(VersioningScheme.ThreePart, 1, null, []) with { Bump = Bump.Patch, ConfiguredBase = V("1.0") }).Should().Be("1.0.0");
        Next(Input(VersioningScheme.ThreePart, 10, "1.3.10", Taken("1.3.10")) with { Bump = Bump.Patch, Hotfix = true }).Should().Be("1.3.11");
    }

    [Test]
    public void Minor_starts_the_next_line()
    {
        var result = ReleaseNumbering.Next(Input(VersioningScheme.ThreePart, 10, "1.3.10", Taken("1.3.10")) with { Bump = Bump.Minor });

        result.Version.ToNormalizedString().Should().Be("1.4.0");
        result.Line.Should().Be(new Line(1, 4, null));
    }

    [Test]
    public void Four_part_counts_the_revision_and_patch_moves_the_patch_line()
    {
        var input = Input(VersioningScheme.FourPart, 1, "1.2.3.4", Taken("1.2.3.4", "1.2.3.2"));

        Next(input).Should().Be("1.2.3.5");
        Next(input with { Bump = Bump.Patch }).Should().Be("1.2.4");
    }

    [Test]
    public void Calendar_uses_the_period_of_now_and_ignores_the_bump_and_the_base()
    {
        var scheme = VersioningScheme.Parse("calendar:YYYY.MM.N");
        var input = Input(scheme, 1, "2026.11.3", Taken("2026.11.3", "2026.12.0", "2026.12.1")) with { Bump = Bump.Major, ConfiguredBase = V("3.0") };

        var result = ReleaseNumbering.Next(input);

        result.Version.ToNormalizedString().Should().Be("2026.12.2");
        result.Line.Should().Be(new Line(2026, 12, null));
        Next(input with { ReleaseBase = null, Taken = [] }).Should().Be("2026.12.0");
    }

    [Test]
    public void Calendar_has_no_hotfixes()
    {
        var scheme = VersioningScheme.Parse("calendar:YYYY.MM.N");
        var stable = () => ReleaseNumbering.Next(Input(scheme, 1, "2026.12.0", Taken("2026.12.0")) with { Hotfix = true });
        var preview = () => ReleaseNumbering.Next(Input(scheme, 1, "2026.12.0", Taken("2026.12.0")) with { Hotfix = true, IsStable = false, Stage = "dev" });

        stable.Should().Throw<VersioningException>().Which.Error.Should().Be(VersioningError.HotfixNotAllowed);
        preview.Should().Throw<VersioningException>().Which.Error.Should().Be(VersioningError.HotfixNotAllowed);
    }

    [Test]
    public void First_release_comes_from_the_configured_base()
    {
        var result = ReleaseNumbering.Next(Input(VersioningScheme.ThreePart, 10, null, []) with { ConfiguredBase = V("1.2") });

        result.Version.ToNormalizedString().Should().Be("1.2.0");
        result.Line.Should().Be(new Line(1, 2, null));
    }

    [Test]
    public void First_release_without_a_base_needs_one()
    {
        var act = () => ReleaseNumbering.Next(Input(VersioningScheme.ThreePart, 1, null, []));

        act.Should().Throw<VersioningException>()
            .Which.Should().Match<VersioningException>(x => x.Error == VersioningError.BaseRequired
                && x.Message.Contains("--base", StringComparison.Ordinal) && x.Message.Contains("versioneer.yml", StringComparison.Ordinal));
    }

    [Test]
    public void No_release_base_while_releases_exist_is_out_of_order_for_stable_only()
    {
        var input = Input(VersioningScheme.ThreePart, 1, null, Taken("1.2.4")) with { ConfiguredBase = V("1.0") };
        var act = () => ReleaseNumbering.Next(input);

        act.Should().Throw<VersioningException>()
            .Which.Should().Match<VersioningException>(x => x.Error == VersioningError.OutOfOrder && x.Message.Contains("release tags or markers exist on other histories", StringComparison.Ordinal));
        Next(input with { IsStable = false, Stage = "dev" }).Should().Be("1.0.0-u20261226-102030-dev");
    }

    [Test]
    [Arguments(Bump.Minor, "1.1.0")]
    [Arguments(Bump.Major, "2.0.0")]
    public void First_release_bumps_the_configured_base(Bump bump, string expected)
    {
        var input = Input(VersioningScheme.ThreePart, 1, null, []) with { ConfiguredBase = V("1.0"), Bump = bump };

        Next(input).Should().Be(expected);
        Next(input with { IsStable = false, Stage = "dev" }).Should().Be($"{expected}-u20261226-102030-dev");
    }

    [Test]
    public void First_release_on_four_part_bumps_the_patch_of_the_configured_base()
    {
        Next(Input(VersioningScheme.FourPart, 1, null, []) with { ConfiguredBase = V("1.2.3"), Bump = Bump.Patch }).Should().Be("1.2.4");
    }

    [Test]
    public void Configured_base_keeps_its_metadata_through_a_bump()
    {
        var input = Input(VersioningScheme.ThreePart, 1, null, []) with { ConfiguredBase = V("1.0.0+abc") };

        ReleaseNumbering.Next(input).Version.ToFullString().Should().Be("1.0.0+abc");
        ReleaseNumbering.Next(input with { Bump = Bump.Minor }).Version.ToFullString().Should().Be("1.1.0+abc");
    }

    [Test]
    [Arguments(Bump.None, "1.2.5")]
    [Arguments(Bump.Minor, "1.3.0")]
    public void Configured_base_is_ignored_once_a_release_base_exists(Bump bump, string expected)
    {
        Next(Input(VersioningScheme.ThreePart, 1, "1.2.4", Taken("1.2.4")) with { ConfiguredBase = V("5.0"), Bump = bump }).Should().Be(expected);
    }

    [Test]
    public void Remedies_replace_the_ways_out_of_a_refusal()
    {
        var remedies = new ReleaseRemedies("change the step", "ask someone", "not a hotfix", "not a preview");
        var act = () => ReleaseNumbering.Next(Input(VersioningScheme.ThreePart, 1, null, Taken("1.2.4")) with { Remedies = remedies });

        act.Should().Throw<VersioningException>().Which.Message.Should().EndWith("none is in this commit's history: ask someone.");
    }

    [Test]
    public void Unmerged_marker_above_the_release_base_is_out_of_order()
    {
        var taken = new[] { new TakenVersion(V("1.3.10"), true), new TakenVersion(V("1.3.20"), false) };
        var input = Input(VersioningScheme.ThreePart, 10, "1.3.10", taken);
        var act = () => ReleaseNumbering.Next(input);

        act.Should().Throw<VersioningException>()
            .Which.Should().Match<VersioningException>(x => x.Error == VersioningError.OutOfOrder && x.Message.Contains("has 1.3.20 in line 1.3", StringComparison.Ordinal));
        Next(input with { IsStable = false, Stage = "dev" }).Should().Be("1.3.30-u20261226-102030-dev", "a prerelease never refuses");
        Next(input with { Bump = Bump.Minor }).Should().Be("1.4.0", "a new line continues no other history");
    }

    [Test]
    public void Hotfix_without_a_release_base_is_refused()
    {
        var act = () => ReleaseNumbering.Next(Input(VersioningScheme.ThreePart, 10, null, []) with { Hotfix = true, ConfiguredBase = V("1.0") });

        act.Should().Throw<VersioningException>().Which.Error.Should().Be(VersioningError.HotfixNotAllowed);
    }

    [Test]
    public void Hotfix_room_rules_apply_to_taken_markers()
    {
        var taken = () => ReleaseNumbering.Next(Input(VersioningScheme.ThreePart, 10, "1.3.10", [new TakenVersion(V("1.3.10"), true), new TakenVersion(V("1.3.11"), false)]) with { Hotfix = true });
        var full = () => ReleaseNumbering.Next(Input(VersioningScheme.ThreePart, 10, "1.3.19", Taken("1.3.19")) with { Hotfix = true });

        taken.Should().Throw<VersioningException>().Which.Error.Should().Be(VersioningError.HotfixRoomTaken);
        full.Should().Throw<VersioningException>().Which.Error.Should().Be(VersioningError.HotfixRoomFull);
    }

    [Test]
    public void Hotfix_preview_takes_the_next_patch_or_previews_a_new_line()
    {
        var input = Input(VersioningScheme.ThreePart, 10, "1.3.10", Taken("1.3.10", "1.3.20")) with { Hotfix = true, IsStable = false, Stage = "dev" };

        var preview = ReleaseNumbering.Next(input);
        preview.Version.ToNormalizedString().Should().Be("1.3.11-u20261226-102030-dev");
        preview.Hotfix.Should().BeTrue();
        var minor = ReleaseNumbering.Next(input with { Bump = Bump.Minor });
        minor.Version.ToNormalizedString().Should().Be("1.4.0-u20261226-102030-dev");
        minor.Hotfix.Should().BeFalse();
    }

    [Test]
    public void Prerelease_label_uses_the_clock_stage_prefix_and_postfix()
    {
        var input = Input(VersioningScheme.ThreePart, 10, "1.3.20", Taken("1.3.20")) with { IsStable = false, Stage = "none" };

        Next(input).Should().Be("1.3.30-u20261226-102030-none");
        Next(input with { Prefix = "pr", Postfix = "feature/x" }).Should().Be("1.3.30-pr-u20261226-102030-none-feature-x");
        Next(input with { UtcNow = Now.AddTicks(9_999_999) }).Should().Be("1.3.30-u20261226-102030-none", "the label has one-second resolution");
        Next(input with { ForceVersion = "9.9.9" }).Should().Be("1.3.30-u20261226-102030-none", "a prerelease ignores the forced version");
    }

    [Test]
    public void Invalid_version_is_refused()
    {
        var act = () => ReleaseNumbering.Next(Input(VersioningScheme.ThreePart, 1, "1.3.2", Taken("1.3.2")) with { IsStable = false, Stage = "dev", PrereleaseFormat = "{Stage}_x" });

        act.Should().Throw<VersioningException>().Which.Error.Should().Be(VersioningError.InvalidVersion);
    }

    [Test]
    public void Unknown_placeholder_is_refused()
    {
        var act = () => ReleaseNumbering.Next(Input(VersioningScheme.ThreePart, 1, "1.3.2", Taken("1.3.2")) with { IsStable = false, Stage = "dev", PrereleaseFormat = "{Nope}" });

        act.Should().Throw<VersioningException>().Which.Error.Should().Be(VersioningError.InvalidFormat);
    }

    [Test]
    public void Forced_four_part_version_is_refused_by_an_ecosystem_with_three_parts()
    {
        EcosystemRegistry.Default.TryGet("semver", out var semver).Should().BeTrue();
        var act = () => ReleaseNumbering.Next(Input(VersioningScheme.FourPart, 1, null, []) with { ForceVersion = "1.2.3.4", Ecosystem = semver! });

        act.Should().Throw<VersioningException>().Which.Error.Should().Be(VersioningError.InvalidVersion);
    }

    [Test]
    public void Forced_version_is_used_with_metadata()
    {
        var result = ReleaseNumbering.Next(Input(VersioningScheme.ThreePart, 10, "1.3.10", Taken("1.3.10")) with { ForceVersion = "2.0.0", Metadata = "abc" });

        result.Should().Match<ReleaseNumberingResult>(x => x.Forced && !x.Hotfix && x.Line == new Line(2, 0, null));
        result.Version.ToFullString().Should().Be("2.0.0+abc");
    }

    [Test]
    public void Forced_version_that_exists_is_refused()
    {
        var act = () => ReleaseNumbering.Next(Input(VersioningScheme.ThreePart, 10, "1.3.10", [new TakenVersion(V("1.3.20"), false)]) with { ForceVersion = "1.3.20" });

        act.Should().Throw<VersioningException>().Which.Error.Should().Be(VersioningError.VersionExists);
    }

    [Test]
    [Arguments("three-part", "1.2.3.4", VersioningError.VersionNotInScheme)]
    [Arguments("calendar:YYYY.MM.N", "2027.1.0", VersioningError.VersionNotInScheme)]
    [Arguments("calendar:YYYY.MM.N", "2026.13.0", VersioningError.VersionNotInScheme)]
    [Arguments("three-part", "1.2.3-beta", VersioningError.InvalidRequest)]
    [Arguments("three-part", "not-a-version", VersioningError.InvalidRequest)]
    public void Forced_version_must_be_a_stable_version_in_the_scheme_and_not_in_the_future(string scheme, string forced, VersioningError expected)
    {
        var act = () => ReleaseNumbering.Next(Input(VersioningScheme.Parse(scheme), 1, null, []) with { ForceVersion = forced });

        act.Should().Throw<VersioningException>().Which.Error.Should().Be(expected);
    }

    [Test]
    public void Forced_version_in_the_current_period_is_allowed()
    {
        Next(Input(VersioningScheme.Parse("calendar:YYYY.MM.N"), 1, null, []) with { ForceVersion = "2026.12.5" }).Should().Be("2026.12.5");
    }

    private static string Next(ReleaseNumberingInput input) => ReleaseNumbering.Next(input).Version.ToNormalizedString();

    private static NuGetVersion V(string value) => NuGetVersion.Parse(value);

    private static TakenVersion[] Taken(params string[] values) => [.. values.Select(x => new TakenVersion(V(x), true))];

    private static ReleaseNumberingInput Input(VersioningScheme scheme, int step, string? releaseBase, TakenVersion[] taken)
    {
        EcosystemRegistry.Default.TryGet("nuget", out var ecosystem).Should().BeTrue();
        return new ReleaseNumberingInput(
            "nuget/Test.Package",
            scheme,
            step,
            taken,
            releaseBase == null ? null : V(releaseBase),
            false,
            Bump.None,
            null,
            true,
            "production",
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            Now,
            ecosystem!);
    }
}
