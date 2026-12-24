// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseNamingTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.Threading.Tasks;
using AwesomeAssertions;
using NuGet.Versioning;
using TUnit.Core;
using Versioneer.Client.Configuration;
using Versioneer.Client.ReleaseStore;

/// <summary>The names of release tags and pending markers, and the refspecs that fetch them.</summary>
public sealed class ReleaseNamingTests
{
    [Test]
    public async Task The_defaults_name_tags_like_SPP_and_markers_under_refs_versioneer_pending()
    {
        var naming = ReleaseNaming.Create(null, null, null);
        var version = NuGetVersion.Parse("1.3.20+sha.abc");

        naming.TagPrefix.Should().Be("v.");
        naming.MarkerPrefix.Should().Be("refs/versioneer/pending/");
        naming.Remote.Should().Be("origin");
        naming.TagName(version).Should().Be("v.1.3.20", "metadata isn't part of the name");
        naming.TagRef(version).Should().Be("refs/tags/v.1.3.20");
        naming.MarkerRef(version).Should().Be("refs/versioneer/pending/v.1.3.20");
        naming.TagName(NuGetVersion.Parse("1.3.1.0")).Should().Be("v.1.3.1", "SPP's ReleaseTagFormat uses the normalized string too");
        naming.TagName(NuGetVersion.Parse("1.3.1.4")).Should().Be("v.1.3.1.4");
        naming.ListPatterns().Should().Equal("refs/tags/v.*", "refs/versioneer/pending/v.*");
        naming.FetchRefspecs().Should().Equal("+refs/tags/v.*:refs/tags/v.*", "+refs/versioneer/pending/*:refs/versioneer/pending/*");
        await Task.CompletedTask;
    }

    [Test]
    public async Task A_unit_pattern_puts_the_unit_into_the_tag_and_the_marker()
    {
        var naming = ReleaseNaming.Create("Unit/v.*", "refs/custom/pending/", "upstream");
        var version = NuGetVersion.Parse("1.3.20");

        naming.TagPrefix.Should().Be("Unit/v.");
        naming.TagRef(version).Should().Be("refs/tags/Unit/v.1.3.20");
        naming.MarkerRef(version).Should().Be("refs/custom/pending/Unit/v.1.3.20");
        naming.FetchRefspecs().Should().Equal("+refs/tags/Unit/v.*:refs/tags/Unit/v.*", "+refs/custom/pending/*:refs/custom/pending/*");
        naming.Remote.Should().Be("upstream");
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("refs/tags/v.1.3.20", "1.3.20", nameof(ReleaseRefKind.Release))]
    [Arguments("refs/tags/v.1.3.1.0", "1.3.1", nameof(ReleaseRefKind.Release))]
    [Arguments("refs/versioneer/pending/v.2.0.0", "2.0.0", nameof(ReleaseRefKind.Pending))]
    public async Task Stable_refs_are_parsed(string refName, string version, string kind)
    {
        var naming = ReleaseNaming.Create(null, null, null);

        naming.TryParseRef(refName, out var parsed, out var parsedKind).Should().BeTrue();
        VersionComparer.Version.Equals(parsed, NuGetVersion.Parse(version)).Should().BeTrue();
        parsedKind.Should().Be(Enum.Parse<ReleaseRefKind>(kind));
        naming.IsRefOf(refName, NuGetVersion.Parse(version), out _).Should().BeTrue("an equivalent name is the same version");
        naming.IsRefOf(refName, NuGetVersion.Parse("9.9.9"), out _).Should().BeFalse();
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("refs/tags/v.1.3.20-beta")]
    [Arguments("refs/tags/v.")]
    [Arguments("refs/tags/v.x")]
    [Arguments("refs/tags/Unit/v.1.0.0")]
    [Arguments("refs/tags/1.0.0")]
    [Arguments("refs/heads/v.1.0.0")]
    [Arguments("refs/versioneer/pending/Unit/v.1.0.0")]
    [Arguments("refs/versioneer/other/v.1.0.0")]
    public async Task Other_refs_and_prereleases_are_not_parsed(string refName)
    {
        ReleaseNaming.Create(null, null, null).TryParseRef(refName, out var version, out _).Should().BeFalse();
        version.Should().BeNull();
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("v.")]
    [Arguments("v.[0-9]*")]
    [Arguments("v?*")]
    [Arguments("*")]
    [Arguments("v *")]
    [Arguments("-v*")]
    [Arguments("/v*")]
    [Arguments("refs/tags/v.*")]
    [Arguments("a..b*")]
    [Arguments("v:*")]
    public async Task A_tag_pattern_must_be_a_prefix_followed_by_a_star(string pattern)
    {
        var create = () => ReleaseNaming.Create(pattern, null, null);

        create.Should().Throw<FormatException>().WithMessage("The tag pattern*");
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("refs/versioneer/pending")]
    [Arguments("refs/tags/pending/")]
    [Arguments("refs/heads/pending/")]
    [Arguments("refs/remotes/pending/")]
    [Arguments("versioneer/pending/")]
    [Arguments("refs/")]
    [Arguments("refs/a b/")]
    [Arguments("refs/a*/")]
    [Arguments("refs/a/../b/")]
    public async Task A_marker_prefix_must_be_a_namespace_of_its_own_under_refs(string prefix)
    {
        var create = () => ReleaseNaming.Create(null, prefix, null);

        create.Should().Throw<FormatException>().WithMessage("The marker prefix*");
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("")]
    [Arguments("-upload-pack=evil")]
    [Arguments("my remote")]
    public async Task A_remote_must_be_a_name_or_URL(string remote)
    {
        var create = () => ReleaseNaming.Create(null, null, remote);

        create.Should().Throw<FormatException>().WithMessage("The remote*");
        ReleaseNaming.Create(null, null, "https://example.com/repo.git").Remote.Should().Be("https://example.com/repo.git");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Options_win_over_the_configuration_which_wins_over_the_defaults()
    {
        var config = VersioneerConfig.Empty with { TagPattern = "Unit/v.*", Remote = "upstream", MarkerPrefix = "refs/custom/" };

        ReleaseNaming.Resolve(config, " Other/v.* ", "fork").Should().Be(ReleaseNaming.Create("Other/v.*", "refs/custom/", "fork"));
        ReleaseNaming.Resolve(config, " ", null).Should().Be(ReleaseNaming.Create("Unit/v.*", "refs/custom/", "upstream"));
        ReleaseNaming.Resolve(VersioneerConfig.Empty, null, null).Should().Be(ReleaseNaming.Create(null, null, null));
        await Task.CompletedTask;
    }
}
