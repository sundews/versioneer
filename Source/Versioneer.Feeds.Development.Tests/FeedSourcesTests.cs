// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedSourcesTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds.Development.Tests;

using System.Linq;
using AwesomeAssertions;
using TUnit.Core;

/// <summary>The source registry: types, ecosystems and URLs (ADR 0016).</summary>
public sealed class FeedSourcesTests
{
    [Test]
    public void Each_source_fits_its_ecosystems()
    {
        FeedSources.All.Select(x => x.Type).Should().Equal("nuget-v3", "npm", "cargo-sparse");
        FeedSources.Fits("nuget-v3", "nuget").Should().BeTrue();
        FeedSources.Fits("nuget-v3", "semver").Should().BeFalse();
        FeedSources.Fits("npm", "semver").Should().BeTrue();
        FeedSources.Fits("cargo-sparse", "SemVer").Should().BeTrue();
        FeedSources.Fits("git", "nuget").Should().BeTrue();
        FeedSources.Fits("file", "semver").Should().BeTrue();
        FeedSources.Fits("maven", "nuget").Should().BeFalse();
        FeedSources.For("semver").Select(x => x.Type).Should().Equal("npm", "cargo-sparse");
    }

    [Test]
    [Arguments("cargo-sparse", null, "https://index.crates.io/")]
    [Arguments("cargo-sparse", "sparse+https://index.crates.io/", "https://index.crates.io/")]
    [Arguments("npm", "https://npm.pkg.github.com", "https://npm.pkg.github.com/")]
    [Arguments("npm", "https://pkgs.example.com/npm/registry", "https://pkgs.example.com/npm/registry/")]
    [Arguments("cargo-sparse", "https://registry.example.com/index", "https://registry.example.com/index/")]
    [Arguments("nuget-v3", " https://api.nuget.org/v3/index.json ", "https://api.nuget.org/v3/index.json")]
    public void Feed_urls_default_to_the_public_registry_and_drop_sparse(string type, string? url, string expected)
    {
        FeedSources.TryParseUrl(FeedSources.Find(type)!, url, out var uri, out var error).Should().BeTrue(error);
        uri!.AbsoluteUri.Should().Be(expected);
    }

    [Test]
    [Arguments("https://ci:s3cret@npm.internal.example/")]
    [Arguments("https://npm.internal.example/?access_token=s3cret")]
    [Arguments("https://npm.internal.example/#s3cret")]
    public void Feed_urls_with_credentials_a_query_or_a_fragment_are_refused(string url)
    {
        FeedSources.TryParseUrl(FeedSources.Find("npm")!, url, out _, out var error).Should().BeFalse();
        error.Should().Contain("credentials, a query or a fragment").And.NotContain("s3cret");
    }

    [Test]
    public void Versions_are_ordered_highest_first_with_unparsable_ones_last()
    {
        FeedSources.HighestFirst(["1.0.0", "latest", "2.0.0-beta", "1.10.0", "2.0.0"], x => x)
            .Should().Equal("2.0.0", "2.0.0-beta", "1.10.0", "1.0.0", "latest");
    }

    [Test]
    [Arguments("nuget-v3", "Acme.Tool", null, null)]
    [Arguments("nuget-v3", "Acme.Tool", "acme.tool", null)]
    [Arguments("nuget-v3", "Acme.Tool", "Acme.Other", "Acme.Other")]
    [Arguments("npm", "my-tool", " my-tool ", null)]
    [Arguments("npm", "my-tool", "@acme/my-tool", "@acme/my-tool")]
    [Arguments("npm", "my-tool", "My-Tool", "My-Tool")]
    [Arguments("cargo-sparse", "my-tool", "my_tool", null)]
    [Arguments("cargo-sparse", "my-tool", "other", "other")]
    public void A_feed_name_that_is_the_default_is_not_stored(string type, string packageName, string? name, string? expected) =>
        FeedSources.StoredName(FeedSources.Find(type)!, packageName, name).Should().Be(expected);

    [Test]
    [Arguments("ftp://example.com")]
    [Arguments("index.crates.io")]
    public void Feed_urls_must_be_absolute_http_or_https(string url)
    {
        FeedSources.TryParseUrl(FeedSources.Find("cargo-sparse")!, url, out _, out var error).Should().BeFalse();
        error.Should().Contain("isn't a cargo-sparse feed URL");
    }
}
