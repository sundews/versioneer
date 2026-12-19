// --------------------------------------------------------------------------------------------------------------------
// <copyright file="NpmSourceTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds.Development.Tests;

using System;
using System.Globalization;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Feeds.Http;
using Versioneer.Feeds.Sources;

/// <summary>The npm source: the full packument's versions and time (ADR 0016), from recorded responses.</summary>
public sealed class NpmSourceTests
{
    private static readonly Uri Npmjs = new("https://registry.npmjs.org");

    [Test]
    public async Task A_plain_package_lists_its_versions_with_their_publish_times()
    {
        using var registry = new RecordedRegistry().File("https://registry.npmjs.org/string-padder", "npm/string-padder.json");

        var result = await Read(registry, Npmjs, "string-padder");

        registry.Requested.Should().Equal("https://registry.npmjs.org/string-padder");
        result.Type.Should().Be("npm");
        result.Url.Should().Be(Npmjs);
        result.Name.Should().Be("string-padder");
        result.Found.Should().BeTrue();
        result.Warnings.Should().BeEmpty();
        result.Versions.Should().Equal(
            new FeedVersion("1.0.0", FeedVersionState.Listed, At("2023-03-14T09:26:53.589Z")),
            new FeedVersion("1.0.1", FeedVersionState.Listed, At("2023-04-02T17:05:11.004Z")),
            new FeedVersion("1.1.0", FeedVersionState.Listed, At("2023-09-21T12:40:07.318Z")),
            new FeedVersion("2.0.0", FeedVersionState.Listed, At("2024-02-08T08:15:42.771Z")));
    }

    [Test]
    public async Task The_full_packument_is_asked_for()
    {
        using var registry = new RecordedRegistry().File("https://registry.npmjs.org/string-padder", "npm/string-padder.json");

        await Read(registry, Npmjs, "string-padder");

        registry.Accept["https://registry.npmjs.org/string-padder"].Should().Be("application/json");
    }

    [Test]
    public async Task A_scoped_name_is_sent_with_the_slash_encoded_and_its_prereleases_are_listed()
    {
        using var registry = new RecordedRegistry().File("https://registry.npmjs.org/@acme%2fmy-tool", "npm/acme-my-tool.json");

        var result = await Read(registry, Npmjs, "@acme/my-tool");

        registry.Requested.Should().Equal("https://registry.npmjs.org/@acme%2fmy-tool");
        result.Name.Should().Be("@acme/my-tool");
        result.Found.Should().BeTrue();
        result.Versions.Should().Equal(
            new FeedVersion("0.1.0", FeedVersionState.Listed, At("2024-05-06T10:00:01.120Z")),
            new FeedVersion("0.2.0-beta.1", FeedVersionState.Listed, At("2024-06-11T14:22:33.456Z")),
            new FeedVersion("0.2.0-beta.2", FeedVersionState.Listed, At("2024-06-18T09:47:12.001Z")),
            new FeedVersion("0.2.0", FeedVersionState.Listed, At("2024-07-01T07:30:00.000Z")),
            new FeedVersion("1.0.0-rc.1", FeedVersionState.Listed, At("2024-11-20T16:05:59.999Z")));
    }

    [Test]
    public async Task Deprecated_versions_are_listed_and_versions_only_in_time_are_unpublished()
    {
        using var registry = new RecordedRegistry().File("https://registry.npmjs.org/legacy-logger", "npm/legacy-logger.json");

        var result = await Read(registry, Npmjs, "legacy-logger");

        result.Found.Should().BeTrue();
        result.Warnings.Should().BeEmpty();
        result.Versions.Should().Equal(
            new FeedVersion("1.0.0", FeedVersionState.Listed, At("2019-01-10T11:11:11.111Z")),
            new FeedVersion("1.1.0", FeedVersionState.Listed, At("2019-06-30T22:01:45.500Z")),
            new FeedVersion("2.0.0", FeedVersionState.Listed, At("2021-08-03T05:59:59.059Z")),
            new FeedVersion("2.0.1", FeedVersionState.Listed, At("2021-08-04T06:12:30.250Z")),
            new FeedVersion("1.2.0", FeedVersionState.Unpublished, At("2020-02-14T13:37:00.000Z")));
    }

    [Test]
    public async Task A_package_unpublished_entirely_is_found_with_every_version_unpublished()
    {
        using var registry = new RecordedRegistry().File("https://registry.npmjs.org/gone-package", "npm/gone-package.json");

        var result = await Read(registry, Npmjs, "gone-package");

        result.Found.Should().BeTrue();
        result.Warnings.Should().BeEmpty();
        result.Versions.Should().Equal(
            new FeedVersion("0.1.0", FeedVersionState.Unpublished, At("2022-10-01T08:00:00.500Z")),
            new FeedVersion("0.2.0", FeedVersionState.Unpublished, null),
            new FeedVersion("1.0.0", FeedVersionState.Unpublished, At("2022-12-24T18:30:00.000Z")));
    }

    [Test]
    public async Task An_unknown_package_is_not_found()
    {
        using var registry = new RecordedRegistry().Status("https://registry.npmjs.org/no-such-package", HttpStatusCode.NotFound);

        var result = await Read(registry, Npmjs, "no-such-package");

        registry.Requested.Should().Equal("https://registry.npmjs.org/no-such-package");
        result.Found.Should().BeFalse();
        result.Versions.Should().BeEmpty();
        result.Warnings.Should().BeEmpty();
    }

    [Test]
    [Arguments("https://pkgs.dev.azure.com/acme/_packaging/tools/npm/registry")]
    [Arguments("https://pkgs.dev.azure.com/acme/_packaging/tools/npm/registry/")]
    public async Task The_name_is_appended_to_a_registry_url_with_a_path(string url)
    {
        const string Packument = "https://pkgs.dev.azure.com/acme/_packaging/tools/npm/registry/@acme%2fmy-tool";
        using var registry = new RecordedRegistry().File(Packument, "npm/acme-my-tool.json");

        var result = await Read(registry, new Uri(url), "@acme/my-tool");

        registry.Requested.Should().Equal(Packument);
        result.Url.Should().Be(new Uri(url));
        result.Versions.Should().HaveCount(5);
    }

    [Test]
    [Arguments("https://registry.npmjs.org", "https://registry.npmjs.org/string-padder")]
    [Arguments("https://npm.pkg.github.com/", "https://npm.pkg.github.com/string-padder")]
    [Arguments("http://localhost:4873/verdaccio", "http://localhost:4873/verdaccio/string-padder")]
    public async Task The_name_is_appended_to_a_registry_url_with_or_without_a_trailing_slash(string url, string expected)
    {
        using var registry = new RecordedRegistry().File(expected, "npm/string-padder.json");

        var result = await Read(registry, new Uri(url), "string-padder");

        registry.Requested.Should().Equal(expected);
        result.Found.Should().BeTrue();
    }

    [Test]
    [Arguments("{\"versions\": {")]
    [Arguments("<html><body>Sign in</body></html>")]
    [Arguments("[]")]
    [Arguments("\"string-padder\"")]
    [Arguments("{}")]
    [Arguments("{\"name\": \"string-padder\", \"versions\": []}")]
    [Arguments("{\"name\": \"string-padder\", \"time\": \"2023-03-14T09:26:53.589Z\"}")]
    public async Task An_answer_that_isnt_a_packument_is_an_invalid_response(string body)
    {
        using var registry = new RecordedRegistry().Body("https://registry.npmjs.org/string-padder", body);

        var read = () => Read(registry, Npmjs, "string-padder");

        (await read.Should().ThrowAsync<FeedException>()).Which.Error.Should().Be(FeedError.InvalidResponse);
    }

    [Test]
    public async Task A_publish_time_that_isnt_a_time_is_left_out_with_a_warning()
    {
        using var registry = new RecordedRegistry().Body(
            "https://registry.npmjs.org/string-padder",
            """{"name": "string-padder", "versions": {"1.0.0": {}, "1.0.1": {}}, "time": {"1.0.0": "yesterday", "1.0.1": 42}}""");

        var result = await Read(registry, Npmjs, "string-padder");

        result.Versions.Should().Equal(
            new FeedVersion("1.0.0", FeedVersionState.Listed, null),
            new FeedVersion("1.0.1", FeedVersionState.Listed, null));
        result.Warnings.Should().HaveCount(2);
        result.Warnings[0].Should().Contain("1.0.0").And.Contain("yesterday");
    }

    [Test]
    public void The_feed_name_is_the_package_name()
    {
        var source = FeedSources.Find("npm")!;

        source.Should().BeOfType<NpmSource>();
        source.FeedName("@acme/my-tool").Should().Be("@acme/my-tool");
        source.FeedName("string-padder").Should().Be("string-padder");
        source.DefaultUrl.AbsoluteUri.Should().Be("https://registry.npmjs.org/");
        source.Ecosystems.Should().Contain("semver");
    }

    private static DateTimeOffset At(string time) => DateTimeOffset.Parse(time, CultureInfo.InvariantCulture);

    private static async Task<FeedReadResult> Read(RecordedRegistry registry, Uri feedUrl, string name)
    {
        using var client = new FeedClient(FeedFetchPolicy.Permissive("Versioneer.Tests"), registry);
        return await FeedSources.Find("npm")!.ReadAsync(client, feedUrl, name, CancellationToken.None);
    }
}
