// --------------------------------------------------------------------------------------------------------------------
// <copyright file="NuGetV3SourceTests.cs" company="Sundews">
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

/// <summary>The <c>nuget-v3</c> source: the flat container for versions, the registration for states and publish times (ADR 0016).</summary>
public sealed class NuGetV3SourceTests
{
    private const string Feed = "https://api.nuget.org/v3/index.json";
    private const string FlatContainer = "https://api.nuget.org/v3-flatcontainer/";
    private const string Registration = "https://api.nuget.org/v3/registration5-gz-semver2/";
    private const string WidgetsFlat = FlatContainer + "acme.widgets/index.json";
    private const string WidgetsRegistration = Registration + "acme.widgets/index.json";
    private const string BaGetFeed = "https://packages.example.com/v3/index.json";

    [Test]
    public void The_source_reads_nuget_feeds_by_id()
    {
        var source = new NuGetV3Source();

        source.Type.Should().Be("nuget-v3");
        source.DefaultUrl.AbsoluteUri.Should().Be(Feed);
        source.Ecosystems.Should().Equal("nuget");
        source.FeedName("Acme.Widgets").Should().Be("Acme.Widgets");
        FeedSources.Find("nuget-v3").Should().BeOfType<NuGetV3Source>();
    }

    [Test]
    public async Task Versions_come_from_the_flat_container_and_states_and_times_from_the_registration()
    {
        var registry = NuGetOrg().File(WidgetsFlat, "nuget-v3/acme.widgets/flat-container.json").File(WidgetsRegistration, "nuget-v3/acme.widgets/registration.json");

        var result = await ReadAsync(registry, "Acme.Widgets");

        result.Type.Should().Be("nuget-v3");
        result.Url.AbsoluteUri.Should().Be(Feed);
        result.Name.Should().Be("Acme.Widgets");
        result.Found.Should().BeTrue();
        result.Warnings.Should().BeEmpty();
        result.Versions.Should().Equal(
            new FeedVersion("1.0.0", FeedVersionState.Listed, At("2024-03-04T10:12:53.13+00:00")),
            new FeedVersion("1.0.1", FeedVersionState.Unlisted, null),
            new FeedVersion("1.1.0", FeedVersionState.Listed, At("2024-06-11T08:41:07.517+00:00")),
            new FeedVersion("2.0.0-beta.1", FeedVersionState.Listed, At("2024-09-02T14:03:22.93+00:00")),
            new FeedVersion("2.0.0", FeedVersionState.Listed, At("2024-10-15T09:30:00.07+00:00")),
            new FeedVersion("2.0.0.1", FeedVersionState.Listed, At("2024-11-20T16:45:12.3+00:00")),
            new FeedVersion("2.1.0", FeedVersionState.Listed, null));
        registry.Requested.Should().Equal(Feed, WidgetsFlat, WidgetsRegistration);
        registry.Accept[WidgetsFlat].Should().Be("application/json");
    }

    [Test]
    public async Task Ids_are_lower_cased_in_requests_and_kept_in_the_result()
    {
        var registry = NuGetOrg().File(WidgetsFlat, "nuget-v3/acme.widgets/flat-container.json").File(WidgetsRegistration, "nuget-v3/acme.widgets/registration.json");

        var result = await ReadAsync(registry, "ACME.Widgets");

        result.Name.Should().Be("ACME.Widgets");
        result.Found.Should().BeTrue();
        result.Versions.Should().HaveCount(7);
        registry.Requested.Should().Equal(Feed, WidgetsFlat, WidgetsRegistration);
    }

    [Test]
    public async Task Registration_pages_that_are_not_inlined_are_fetched_by_their_id()
    {
        const string pagedFlat = FlatContainer + "acme.paged/index.json";
        const string pagedRegistration = Registration + "acme.paged/index.json";
        const string firstPage = Registration + "acme.paged/page/1.0.0/1.0.2.json";
        const string secondPage = Registration + "acme.paged/page/1.1.0-rc.1/1.1.0.json";
        var registry = NuGetOrg()
            .File(pagedFlat, "nuget-v3/acme.paged/flat-container.json")
            .File(pagedRegistration, "nuget-v3/acme.paged/registration.json")
            .File(firstPage, "nuget-v3/acme.paged/page-1.0.0-1.0.2.json")
            .File(secondPage, "nuget-v3/acme.paged/page-1.1.0-rc.1-1.1.0.json");

        var result = await ReadAsync(registry, "Acme.Paged");

        result.Warnings.Should().BeEmpty();
        result.Versions.Should().Equal(
            new FeedVersion("1.0.0", FeedVersionState.Listed, At("2023-01-09T11:00:41.48+00:00")),
            new FeedVersion("1.0.1", FeedVersionState.Listed, At("2023-02-17T15:21:09.733+00:00")),
            new FeedVersion("1.0.2", FeedVersionState.Unlisted, null),
            new FeedVersion("1.1.0-rc.1", FeedVersionState.Listed, At("2023-05-22T19:40:18.2+00:00")),
            new FeedVersion("1.1.0", FeedVersionState.Listed, At("2023-06-05T06:58:44.017+00:00")));
        registry.Requested.Should().Equal(Feed, pagedFlat, pagedRegistration, firstPage, secondPage);
    }

    [Test]
    [Arguments("missing")]
    [Arguments("failing")]
    [Arguments("unauthorized")]
    [Arguments("not json")]
    [Arguments("not a registration")]
    [Arguments("page missing")]
    public async Task A_registration_that_cant_be_read_leaves_the_versions_listed_with_a_warning(string registration)
    {
        var registry = NuGetOrg().File(WidgetsFlat, "nuget-v3/acme.widgets/flat-container.json");
        _ = registration switch
        {
            "failing" => registry.Status(WidgetsRegistration, HttpStatusCode.ServiceUnavailable),
            "unauthorized" => registry.Status(WidgetsRegistration, HttpStatusCode.Unauthorized),
            "not json" => registry.Body(WidgetsRegistration, "<html><body>Oops</body></html>", "text/html"),
            "not a registration" => registry.Body(WidgetsRegistration, "{\"count\":0}"),
            "page missing" => registry.Body(WidgetsRegistration, "{\"count\":1,\"items\":[{\"@id\":\"" + Registration + "acme.widgets/page/1.0.0/2.1.0.json\",\"count\":7,\"lower\":\"1.0.0\",\"upper\":\"2.1.0\"}]}"),
            _ => registry,
        };

        var result = await ReadAsync(registry, "Acme.Widgets");

        result.Found.Should().BeTrue();
        result.Versions.Should().Equal(
            new FeedVersion("1.0.0", FeedVersionState.Listed, null),
            new FeedVersion("1.0.1", FeedVersionState.Listed, null),
            new FeedVersion("1.1.0", FeedVersionState.Listed, null),
            new FeedVersion("2.0.0-beta.1", FeedVersionState.Listed, null),
            new FeedVersion("2.0.0", FeedVersionState.Listed, null),
            new FeedVersion("2.0.0.1", FeedVersionState.Listed, null),
            new FeedVersion("2.1.0", FeedVersionState.Listed, null));
        result.Warnings.Should().ContainSingle().Which.Should().Contain("registration of Acme.Widgets").And.Contain(WidgetsRegistration);
    }

    [Test]
    public async Task A_package_the_flat_container_doesnt_know_is_not_found()
    {
        var registry = NuGetOrg();

        var result = await ReadAsync(registry, "Acme.Nothing");

        result.Found.Should().BeFalse();
        result.Name.Should().Be("Acme.Nothing");
        result.Versions.Should().BeEmpty();
        result.Warnings.Should().BeEmpty();
        registry.Requested.Should().Equal(Feed, FlatContainer + "acme.nothing/index.json");
    }

    [Test]
    public async Task Base_urls_without_a_trailing_slash_and_the_plain_registration_type_are_read()
    {
        const string flat = "https://packages.example.com/v3/package/acme.internal/index.json";
        const string registration = "https://packages.example.com/v3/registration/acme.internal/index.json";
        var registry = new RecordedRegistry()
            .File(BaGetFeed, "nuget-v3/baget/index.json")
            .File(flat, "nuget-v3/baget/flat-container.json")
            .File(registration, "nuget-v3/baget/registration.json");

        var result = await ReadAsync(registry, "Acme.Internal", BaGetFeed);

        result.Url.AbsoluteUri.Should().Be(BaGetFeed);
        result.Warnings.Should().BeEmpty();

        // The registration writes 0.9.0.0 and 1.0.0+4f2a9c1: NuGet.Versioning matches them to 0.9.0 and 1.0.0.
        result.Versions.Should().Equal(
            new FeedVersion("0.9.0", FeedVersionState.Listed, At("2025-04-02T08:15:07.2214Z")),
            new FeedVersion("1.0.0", FeedVersionState.Listed, At("2025-05-19T13:47:51.904Z")),
            new FeedVersion("1.0.1-preview.2", FeedVersionState.Unlisted, At("2025-06-03T10:02:33.18Z")));
        registry.Requested.Should().Equal(BaGetFeed, flat, registration);
    }

    [Test]
    public async Task The_registration_falls_back_to_3_4_0_then_any_registrations_base_url()
    {
        const string index = """
            {"version":"3.0.0","resources":[
              {"@id":"https://feed.example.com/registration-any/","@type":"RegistrationsBaseUrl/3.0.0-rc"},
              {"@id":"https://feed.example.com/registration-3.4/","@type":"RegistrationsBaseUrl/3.4.0"},
              {"@id":"https://feed.example.com/flat/","@type":["PackageBaseAddress/3.0.0"]}
            ]}
            """;
        var registry = new RecordedRegistry()
            .Body("https://feed.example.com/index.json", index)
            .Body("https://feed.example.com/flat/acme.widgets/index.json", "{\"versions\":[\"1.0.0\"]}");

        var result = await ReadAsync(registry, "Acme.Widgets", "https://feed.example.com/index.json");

        result.Versions.Should().Equal(new FeedVersion("1.0.0", FeedVersionState.Listed, null));
        result.Warnings.Should().ContainSingle();
        registry.Requested.Should().Equal("https://feed.example.com/index.json", "https://feed.example.com/flat/acme.widgets/index.json", "https://feed.example.com/registration-3.4/acme.widgets/index.json");
    }

    [Test]
    public async Task A_feed_without_a_registration_lists_the_versions_with_a_warning()
    {
        var registry = new RecordedRegistry()
            .Body("https://feed.example.com/index.json", "{\"version\":\"3.0.0\",\"resources\":[{\"@id\":\"https://feed.example.com/flat\",\"@type\":\"PackageBaseAddress/3.0.0\"}]}")
            .Body("https://feed.example.com/flat/acme.widgets/index.json", "{\"versions\":[\"1.0.0\",\"1.1.0-alpha\"]}");

        var result = await ReadAsync(registry, "Acme.Widgets", "https://feed.example.com/index.json");

        result.Versions.Should().Equal(new FeedVersion("1.0.0", FeedVersionState.Listed, null), new FeedVersion("1.1.0-alpha", FeedVersionState.Listed, null));
        result.Warnings.Should().ContainSingle().Which.Should().Contain("no registration resource");
        registry.Requested.Should().Equal("https://feed.example.com/index.json", "https://feed.example.com/flat/acme.widgets/index.json");
    }

    [Test]
    [Arguments("{\"version\":\"3.0.0\",\"resources\":[{\"@id\":\"https://azuresearch-usnc.nuget.org/query\",\"@type\":\"SearchQueryService\"},{\"@id\":\"https://api.nuget.org/v3/registration5-gz-semver2/\",\"@type\":\"RegistrationsBaseUrl/3.6.0\"}]}")]
    [Arguments("{\"version\":\"3.0.0\"}")]
    [Arguments("<!DOCTYPE html><html><body>Not a feed</body></html>")]
    [Arguments(null)]
    public async Task A_service_index_without_a_flat_container_is_an_invalid_response(string? index)
    {
        var registry = index == null ? new RecordedRegistry() : new RecordedRegistry().Body(Feed, index);

        var read = () => ReadAsync(registry, "Acme.Widgets");

        (await read.Should().ThrowAsync<FeedException>()).Which.Error.Should().Be(FeedError.InvalidResponse);
        registry.Requested.Should().Equal(Feed);
    }

    [Test]
    [Arguments("<html><body>Oops</body></html>")]
    [Arguments("{\"items\":[]}")]
    [Arguments("{\"versions\":[1,2]}")]
    [Arguments("[\"1.0.0\"]")]
    public async Task A_flat_container_that_isnt_a_version_list_is_an_invalid_response(string body)
    {
        var registry = NuGetOrg().Body(WidgetsFlat, body).File(WidgetsRegistration, "nuget-v3/acme.widgets/registration.json");

        var read = () => ReadAsync(registry, "Acme.Widgets");

        (await read.Should().ThrowAsync<FeedException>()).Which.Error.Should().Be(FeedError.InvalidResponse);
        registry.Requested.Should().Equal(Feed, WidgetsFlat);
    }

    [Test]
    public async Task A_flat_container_asking_for_credentials_is_unauthorized()
    {
        var registry = NuGetOrg().Status(WidgetsFlat, HttpStatusCode.Unauthorized);

        var read = () => ReadAsync(registry, "Acme.Widgets");

        (await read.Should().ThrowAsync<FeedException>()).Which.Error.Should().Be(FeedError.Unauthorized);
    }

    [Test]
    public async Task A_1900_publish_time_alone_means_unlisted_and_an_earlier_one_means_no_time()
    {
        const string Flat = "https://api.nuget.org/v3-flatcontainer/acme.dates/index.json";
        const string Registration = "https://api.nuget.org/v3/registration5-gz-semver2/acme.dates/index.json";
        using var registry = new RecordedRegistry()
            .File("https://api.nuget.org/v3/index.json", "nuget-v3/index.json")
            .Body(Flat, """{"versions":["1.0.0","1.0.1"]}""")
            .Body(Registration, """
                {"count":1,"items":[{"@id":"https://api.nuget.org/v3/registration5-gz-semver2/acme.dates/index.json#page/1.0.0/1.0.1","count":2,"lower":"1.0.0","upper":"1.0.1","items":[
                  {"catalogEntry":{"id":"Acme.Dates","version":"1.0.0","published":"1900-01-01T00:00:00+00:00"}},
                  {"catalogEntry":{"id":"Acme.Dates","version":"1.0.1","listed":true,"published":"0001-01-01T00:00:00+00:00"}}]}]}
                """);
        using var client = new Versioneer.Feeds.Http.FeedClient(Versioneer.Feeds.Http.FeedFetchPolicy.Permissive("test"), registry);

        var result = await new Versioneer.Feeds.Sources.NuGetV3Source().ReadAsync(client, new System.Uri("https://api.nuget.org/v3/index.json"), "Acme.Dates", CancellationToken.None);

        result.StatesKnown.Should().BeTrue();
        result.Versions.Should().Equal(new FeedVersion("1.0.0", FeedVersionState.Unlisted, null), new FeedVersion("1.0.1", FeedVersionState.Listed, null));
    }

    [Test]
    public async Task States_are_not_known_when_the_registration_fails()
    {
        using var registry = new RecordedRegistry()
            .File("https://api.nuget.org/v3/index.json", "nuget-v3/index.json")
            .Body("https://api.nuget.org/v3-flatcontainer/acme.down/index.json", """{"versions":["1.0.0"]}""")
            .Status("https://api.nuget.org/v3/registration5-gz-semver2/acme.down/index.json", System.Net.HttpStatusCode.ServiceUnavailable);
        using var client = new Versioneer.Feeds.Http.FeedClient(Versioneer.Feeds.Http.FeedFetchPolicy.Permissive("test"), registry);

        var result = await new Versioneer.Feeds.Sources.NuGetV3Source().ReadAsync(client, new System.Uri("https://api.nuget.org/v3/index.json"), "Acme.Down", CancellationToken.None);

        result.StatesKnown.Should().BeFalse();
        result.Warnings.Should().ContainSingle();
    }

    private static RecordedRegistry NuGetOrg() => new RecordedRegistry().File(Feed, "nuget-v3/index.json");

    private static DateTimeOffset At(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);

    private static async Task<FeedReadResult> ReadAsync(RecordedRegistry registry, string name, string feed = Feed)
    {
        using var client = new FeedClient(FeedFetchPolicy.Permissive("versioneer-tests"), registry);
        return await new NuGetV3Source().ReadAsync(client, new Uri(feed), name, CancellationToken.None);
    }
}
