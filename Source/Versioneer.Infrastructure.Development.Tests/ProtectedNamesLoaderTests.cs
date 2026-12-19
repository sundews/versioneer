// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ProtectedNamesLoaderTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

using System;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Names;

/// <summary>Reads <c>Versioneer.Server/protected-names.yaml</c> (plan §6.3).</summary>
public class ProtectedNamesLoaderTests
{
    private static readonly string ShippedFile = Path.Combine(AppContext.BaseDirectory, "Config", "protected-names.yaml");

    [Test]
    public void Shipped_list_loads_and_protects_well_known_names()
    {
        var list = ProtectedNamesLoader.Load([ShippedFile]);

        list.Entries.Should().HaveCountGreaterThan(40);
        list.FindOverlap(Pattern("nuget/Microsoft.Extensions.Foo"))!.Value.Entry.Name.Should().Be("Microsoft");
        list.FindOverlap(Pattern("nuget/Micro*"))!.Value.Entry.Name.Should().Be("Microsoft");
        list.FindOverlap(Pattern("nuget/Sundew*")).Should().BeNull();
    }

    [Test]
    public void All_key_applies_to_every_ecosystem()
    {
        var list = ProtectedNamesLoader.Parse(
            """
            version: 1
            entries:
              - name: Acme
                githubOrgs: [acme]
                patterns:
                  all: ["Acme*"]
            """);

        list.FindOverlap(Pattern("semver/AcmeTool"))!.Value.Entry.Name.Should().Be("Acme");
        list.FindOverlap(Pattern("nuget/Acme.Thing"))!.Value.Pattern.Ecosystem.Should().Be(ClaimPattern.AllEcosystems);
    }

    [Test]
    [Arguments("entries:\n  - name: NoOwner\n    patterns:\n      nuget: [\"NoOwner*\"]")]
    [Arguments("entries:\n  - name: Bad\n    domains: [bad.com]\n    patterns:\n      nuget: [\"Bad*Thing\"]")]
    public void Invalid_entries_are_rejected(string yaml)
    {
        var act = () => ProtectedNamesLoader.Parse(yaml);

        act.Should().Throw<FormatException>();
    }

    [Test]
    public void Patterns_count_matches_the_spike()
    {
        // Versioneer.Development.AotSpike counted 138 patterns in 48 entries on 2026-11-26; entries added since only raise it.
        var list = ProtectedNamesLoader.Load([ShippedFile]);

        list.Entries.Sum(x => x.Patterns.Count).Should().BeGreaterThanOrEqualTo(138);
    }

    private static ClaimPattern Pattern(string value) =>
        ClaimPattern.TryParse(value, EcosystemRegistry.Default, out var pattern, out var error) ? pattern : throw new FormatException(error);
}
