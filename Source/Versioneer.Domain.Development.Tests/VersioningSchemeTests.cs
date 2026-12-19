// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersioningSchemeTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Development.Tests;

using System;
using AwesomeAssertions;
using NuGet.Versioning;
using TUnit.Core;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Versioning;

/// <summary>Scheme names, calendar patterns and the ecosystems that support them (ADR 0010).</summary>
public class VersioningSchemeTests
{
    [Test]
    [Arguments("three-part", "three-part", 3)]
    [Arguments("FOUR-PART", "four-part", 4)]
    [Arguments("calendar:yyyy.mm.n", "calendar:YYYY.MM.N", 3)]
    [Arguments("calendar:YY.MMDD.N", "calendar:YY.MMDD.N", 3)]
    [Arguments("calendar:YYYY.MM.DD.N", "calendar:YYYY.MM.DD.N", 4)]
    public void Names_are_parsed_and_normalized(string value, string name, int parts)
    {
        var scheme = VersioningScheme.Parse(value);

        scheme.Name.Should().Be(name);
        scheme.PartCount.Should().Be(parts);
        VersioningScheme.Parse(name).Should().Be(scheme);
    }

    [Test]
    [Arguments("AutomaticLatestPatch")]
    [Arguments("calendar:")]
    [Arguments("calendar:YYYY.N")]
    [Arguments("calendar:MM.YYYY.N")]
    [Arguments("calendar:YYYY.DD.N")]
    [Arguments("calendar:YYYY.MM.N.N")]
    [Arguments("calendar:YYYY.0M.N")]
    public void Invalid_names_are_rejected(string value) =>
        VersioningScheme.TryParse(value, out _, out _).Should().BeFalse();

    [Test]
    [Arguments("calendar:YYYY.MM.N", "2026.1")]
    [Arguments("calendar:YY.MM.N", "26.1")]
    [Arguments("calendar:YYYY.MMDD.N", "2026.105")]
    [Arguments("calendar:YYYY.MM.DD.N", "2026.1.5")]
    public void Calendar_line_is_the_period_without_zero_padding(string scheme, string line) =>
        VersioningScheme.Parse(scheme).Pattern!.LineAt(new DateTime(2026, 1, 5, 23, 59, 59, DateTimeKind.Utc)).ToString().Should().Be(line);

    [Test]
    [Arguments("three-part", "1.2.3", true)]
    [Arguments("three-part", "1.2.3.4", false)]
    [Arguments("four-part", "1.2.3.4", true)]
    [Arguments("calendar:YYYY.MMDD.N", "2026.229.0", false)]
    [Arguments("calendar:YYYY.MMDD.N", "2024.229.0", true)]
    [Arguments("calendar:YYYY.MM.DD.N", "2026.4.31.0", false)]
    public void Fits(string scheme, string version, bool expected) =>
        VersioningScheme.Parse(scheme).Fits(NuGetVersion.Parse(version)).Should().Be(expected);

    [Test]
    [Arguments("three-part", true, true)]
    [Arguments("four-part", true, false)]
    [Arguments("calendar:YYYY.MM.N", true, true)]
    [Arguments("calendar:YYYY.MM.DD.N", true, false)]
    public void Ecosystems_support_schemes_by_part_count(string scheme, bool nuget, bool semver)
    {
        var parsed = VersioningScheme.Parse(scheme);

        new NuGetEcosystem().SupportsScheme(parsed).Should().Be(nuget);
        new SemVerEcosystem().SupportsScheme(parsed).Should().Be(semver);
    }

    [Test]
    public void Calendar_schemes_have_no_bumps_and_no_manual_line()
    {
        var scheme = VersioningScheme.Parse("calendar:YYYY.MM.N");

        scheme.Bumps.Should().BeEmpty();
        scheme.ManualLine.Should().BeFalse();
        VersioningScheme.ThreePart.Bumps.Should().Equal(Bump.Minor, Bump.Major);
        VersioningScheme.FourPart.Bumps.Should().Equal(Bump.Patch, Bump.Minor, Bump.Major);
    }
}
