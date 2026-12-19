// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ClaimPatternTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Development.Tests;

using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Names;

/// <summary>The claim rules of plan §6.2.</summary>
public class ClaimPatternTests
{
    [Test]
    [Arguments("nuget/Sundew*", "nuget", "sundew", true)]
    [Arguments("nuget/Sundew.Base", "nuget", "sundew.base", false)]
    [Arguments("*:Sundew*", "*", "sundew", true)]
    [Arguments("*/Sundew*", "*", "sundew", true)]
    [Arguments("NuGet/Sundew.*", "nuget", "sundew.", true)]
    public void Valid_patterns_are_parsed(string value, string ecosystem, string normalized, bool isPrefix)
    {
        ClaimPattern.TryParse(value, EcosystemRegistry.Default, out var pattern, out var error).Should().BeTrue(error);

        pattern!.Ecosystem.Should().Be(ecosystem);
        pattern.NormalizedPattern.Should().Be(normalized);
        pattern.IsPrefix.Should().Be(isPrefix);
    }

    [Test]
    [Arguments("nuget/Sun*")]
    [Arguments("nuget/*")]
    [Arguments("nuget/Sun*dew")]
    [Arguments("nuget/Not valid")]
    [Arguments("cobol/Thing")]
    [Arguments("Sundew*")]
    [Arguments("nuget/")]
    public void Invalid_patterns_are_rejected(string value)
    {
        ClaimPattern.TryParse(value, EcosystemRegistry.Default, out _, out var error).Should().BeFalse();
        error.Should().NotBeNullOrEmpty();
    }

    [Test]
    [Arguments("nuget/Sundew*", "nuget/Sundew.Base", true)]
    [Arguments("nuget/Sundew*", "nuget/SundewFoo*", true)]
    [Arguments("nuget/SundewFoo*", "nuget/Sundew*", true)]
    [Arguments("nuget/Sundew*", "semver/Sundew.Base", false)]
    [Arguments("*:Sundew*", "semver/Sundew.Base", true)]
    [Arguments("nuget/Sundew.Base", "nuget/sundew.base", true)]
    [Arguments("nuget/Sundew.Base", "nuget/Sundew.Basement", false)]
    [Arguments("nuget/Sundew.*", "nuget/SundewFoo", false)]
    public void Overlaps_is_symmetric(string left, string right, bool expected)
    {
        var a = Parse(left);
        var b = Parse(right);

        a.Overlaps(b).Should().Be(expected);
        b.Overlaps(a).Should().Be(expected);
    }

    [Test]
    [Arguments("nuget/Sundew*", "nuget/Sundew.Base", true)]
    [Arguments("nuget/Sundew*", "nuget/Sundew.*", true)]
    [Arguments("nuget/Sundew.*", "nuget/Sundew*", false)]
    [Arguments("*:Sundew*", "nuget/Sundew.Base", true)]
    [Arguments("nuget/Sundew*", "*:Sundew.Base", false)]
    [Arguments("nuget/Sundew.Base", "nuget/Sundew.Base", true)]
    public void Covers(string outer, string inner, bool expected) => Parse(outer).Covers(Parse(inner)).Should().Be(expected);

    [Test]
    public void Matches_ignores_case()
    {
        var pattern = Parse("nuget/Sundew*");

        pattern.Matches("nuget", "SUNDEW.Base").Should().BeTrue();
        pattern.Matches("semver", "Sundew.Base").Should().BeFalse();
        pattern.Matches("nuget", "Sund").Should().BeFalse();
    }

    private static ClaimPattern Parse(string value) =>
        ClaimPattern.TryParse(value, EcosystemRegistry.Default, out var pattern, out var error) ? pattern : throw new System.FormatException(error);
}
