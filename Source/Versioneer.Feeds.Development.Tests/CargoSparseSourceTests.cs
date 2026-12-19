// --------------------------------------------------------------------------------------------------------------------
// <copyright file="CargoSparseSourceTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds.Development.Tests;

using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Feeds.Http;
using Versioneer.Feeds.Sources;

/// <summary>The <c>cargo-sparse</c> source, read from recorded index files (ADR 0016).</summary>
public sealed class CargoSparseSourceTests
{
    private const string Index = "https://index.crates.io/";

    private static readonly Uri IndexUrl = new("https://index.crates.io");

    [Test]
    [Arguments("a", "1/a")]
    [Arguments("A", "1/a")]
    [Arguments("cc", "2/cc")]
    [Arguments("CC", "2/cc")]
    [Arguments("syn", "3/s/syn")]
    [Arguments("Syn", "3/s/syn")]
    [Arguments("rand", "ra/nd/rand")]
    [Arguments("RAND", "ra/nd/rand")]
    [Arguments("serde", "se/rd/serde")]
    [Arguments("Serde_JSON", "se/rd/serde_json")]
    [Arguments("proc-macro2", "pr/oc/proc-macro2")]
    public void The_file_of_a_name_is_found_by_its_length_in_lower_case(string name, string path)
    {
        CargoSparseSource.IndexPath(name).Should().Be(path);
    }

    [Test]
    [Arguments("https://index.crates.io", "https://index.crates.io/se/rd/serde")]
    [Arguments("https://index.crates.io/", "https://index.crates.io/se/rd/serde")]
    [Arguments("https://registry.example.com/api/v1/index", "https://registry.example.com/api/v1/index/se/rd/serde")]
    [Arguments("https://registry.example.com/api/v1/index/", "https://registry.example.com/api/v1/index/se/rd/serde")]
    public async Task The_file_is_appended_to_the_index_url_with_or_without_a_trailing_slash(string indexUrl, string expected)
    {
        using var registry = new RecordedRegistry().File(expected, "cargo-sparse/se/rd/serde", "text/plain");
        using var client = Client(registry);

        var result = await new CargoSparseSource().ReadAsync(client, new Uri(indexUrl), "serde", CancellationToken.None);

        registry.Requested.Should().Equal(expected);
        result.Found.Should().BeTrue();
        result.Url.Should().Be(new Uri(indexUrl));
        result.Versions.Select(x => x.Version).Should().Equal("1.0.209", "1.0.210", "1.0.219");
    }

    [Test]
    [Arguments("a", "1/a", "0.0.1", "0.1.0")]
    [Arguments("cc", "2/cc", "1.0.83", "1.2.1")]
    [Arguments("syn", "3/s/syn", "1.0.109", "2.0.87")]
    [Arguments("rand", "ra/nd/rand", "0.8.4", "0.9.1")]
    [Arguments("serde_json", "se/rd/serde_json", "1.0.127", "1.0.140")]
    public async Task Names_of_every_length_are_read_from_their_file(string name, string path, string first, string last)
    {
        using var registry = new RecordedRegistry().File(Index + path, "cargo-sparse/" + path, "text/plain");
        using var client = Client(registry);

        var result = await new CargoSparseSource().ReadAsync(client, IndexUrl, name, CancellationToken.None);

        registry.Requested.Should().Equal(Index + path);
        result.Type.Should().Be("cargo-sparse");
        result.Name.Should().Be(name);
        result.Found.Should().BeTrue();
        result.Versions.Should().NotBeEmpty();
        result.Versions[0].Version.Should().Be(first);
        result.Versions[^1].Version.Should().Be(last);
        result.Warnings.Should().BeEmpty();
    }

    [Test]
    public async Task Yanked_versions_prereleases_and_publish_times_are_read()
    {
        using var registry = new RecordedRegistry().File(Index + "ra/nd/rand", "cargo-sparse/ra/nd/rand", "text/plain");
        using var client = Client(registry);

        var result = await new CargoSparseSource().ReadAsync(client, IndexUrl, "rand", CancellationToken.None);

        result.Versions.Should().Equal(
            new FeedVersion("0.8.4", FeedVersionState.Listed, null),
            new FeedVersion("0.8.5", FeedVersionState.Listed, null),
            new FeedVersion("0.9.0-alpha.1", FeedVersionState.Yanked, null),
            new FeedVersion("0.9.0-beta.0", FeedVersionState.Listed, null),
            new FeedVersion("0.9.0", FeedVersionState.Listed, new DateTimeOffset(2025, 1, 27, 11, 16, 3, TimeSpan.Zero)),
            new FeedVersion("0.9.1", FeedVersionState.Listed, new DateTimeOffset(2025, 4, 17, 9, 37, 43, 162, TimeSpan.Zero)));
    }

    [Test]
    public async Task A_yanked_release_is_yanked_and_the_rest_listed()
    {
        using var registry = new RecordedRegistry().File(Index + "2/cc", "cargo-sparse/2/cc", "text/plain");
        using var client = Client(registry);

        var result = await new CargoSparseSource().ReadAsync(client, IndexUrl, "cc", CancellationToken.None);

        result.Versions.Where(x => x.State == FeedVersionState.Yanked).Select(x => x.Version).Should().Equal("1.2.0");
        result.Versions.Where(x => x.State == FeedVersionState.Listed).Select(x => x.Version).Should().Equal("1.0.83", "1.1.0", "1.2.1");
        result.Versions.Should().AllSatisfy(x => x.PublishedAt.Should().BeNull());
    }

    [Test]
    public async Task An_upper_case_name_requests_the_lower_case_file_and_blank_lines_are_skipped()
    {
        using var registry = new RecordedRegistry().File(Index + "se/rd/serde", "cargo-sparse/se/rd/serde", "text/plain");
        using var client = Client(registry);

        var result = await new CargoSparseSource().ReadAsync(client, IndexUrl, "Serde", CancellationToken.None);

        registry.Requested.Should().Equal(Index + "se/rd/serde");
        result.Name.Should().Be("Serde");
        result.Versions.Should().Equal(
            new FeedVersion("1.0.209", FeedVersionState.Listed, null),
            new FeedVersion("1.0.210", FeedVersionState.Listed, null),
            new FeedVersion("1.0.219", FeedVersionState.Listed, new DateTimeOffset(2025, 3, 9, 19, 25, 41, TimeSpan.Zero)));
    }

    [Test]
    public async Task A_name_not_found_is_retried_with_dashes_and_underscores_swapped()
    {
        using var registry = new RecordedRegistry().File(Index + "se/rd/serde_json", "cargo-sparse/se/rd/serde_json", "text/plain");
        using var client = Client(registry);

        var result = await new CargoSparseSource().ReadAsync(client, IndexUrl, "serde-json", CancellationToken.None);

        registry.Requested.Should().Equal(Index + "se/rd/serde-json", Index + "se/rd/serde_json");
        result.Found.Should().BeTrue();
        result.Name.Should().Be("serde_json");
        result.Versions.Select(x => x.Version).Should().Equal("1.0.127", "1.0.128", "1.0.140");
        result.Versions[^1].PublishedAt.Should().Be(new DateTimeOffset(2025, 3, 3, 8, 48, 14, TimeSpan.Zero));
    }

    [Test]
    public async Task Both_separators_are_swapped_at_once()
    {
        using var registry = new RecordedRegistry().Body(Index + "my/-c/my-crate_rs", """{"name":"my-crate_rs","vers":"0.1.0","deps":[],"cksum":"00","features":{},"yanked":false,"links":null}""", "text/plain");
        using var client = Client(registry);

        var result = await new CargoSparseSource().ReadAsync(client, IndexUrl, "my_crate-rs", CancellationToken.None);

        registry.Requested.Should().Equal(Index + "my/_c/my_crate-rs", Index + "my/-c/my-crate_rs");
        result.Name.Should().Be("my-crate_rs");
        result.Versions.Should().Equal(new FeedVersion("0.1.0", FeedVersionState.Listed, null));
    }

    [Test]
    public async Task An_unknown_crate_is_not_found_after_every_spelling()
    {
        using var registry = new RecordedRegistry();
        using var client = Client(registry);

        var result = await new CargoSparseSource().ReadAsync(client, IndexUrl, "no-such_crate", CancellationToken.None);

        registry.Requested.Should().Equal(Index + "no/-s/no-such_crate", Index + "no/_s/no_such-crate", Index + "no/-s/no-such-crate", Index + "no/_s/no_such_crate");
        result.Should().BeEquivalentTo(new FeedReadResult("cargo-sparse", IndexUrl, "no-such_crate", false, [], []));
    }

    [Test]
    public async Task A_crate_with_mixed_separators_is_found_under_another_spelling()
    {
        // Filed under its exact spelling, foo-bar_baz, but asked for as foo-bar-baz: Cargo tries every spelling.
        using var registry = new RecordedRegistry().Body(Index + "fo/o-/foo-bar_baz", """{"name":"foo-bar_baz","vers":"0.1.0","deps":[],"cksum":"00","features":{},"yanked":false}""", "text/plain");
        using var client = Client(registry);

        var result = await new CargoSparseSource().ReadAsync(client, IndexUrl, "foo-bar-baz", CancellationToken.None);

        result.Found.Should().BeTrue();
        result.Name.Should().Be("foo-bar_baz");
        result.Versions.Select(x => x.Version).Should().Equal("0.1.0");
    }

    [Test]
    public void Spellings_are_capped_and_each_tried_once()
    {
        var spellings = CargoSparseSource.Spellings("a-b-c-d-e-f-g-h").ToList();

        spellings.Should().HaveCount(CargoSparseSource.MaxSpellings).And.OnlyHaveUniqueItems();
        spellings[0].Should().Be("a-b-c-d-e-f-g-h");
        spellings[1].Should().Be("a_b_c_d_e_f_g_h");
        CargoSparseSource.Spellings("serde").Should().Equal("serde");
    }

    [Test]
    public async Task A_451_answer_is_not_found_like_a_404()
    {
        using var registry = new RecordedRegistry().Status(Index + "se/rd/serde", (HttpStatusCode)451);
        using var client = Client(registry);

        var result = await new CargoSparseSource().ReadAsync(client, IndexUrl, "serde", CancellationToken.None);

        result.Found.Should().BeFalse();
    }

    [Test]
    [Arguments(".")]
    [Arguments("..")]
    [Arguments("..ab")]
    [Arguments("....")]
    [Arguments("a/b")]
    public async Task Names_that_are_no_crate_names_are_not_found_without_a_request(string name)
    {
        using var registry = new RecordedRegistry();
        using var client = Client(registry);

        var result = await new CargoSparseSource().ReadAsync(client, IndexUrl, name, CancellationToken.None);

        result.Found.Should().BeFalse();
        registry.Requested.Should().BeEmpty();
    }

    [Test]
    public async Task An_unknown_crate_without_separators_is_asked_for_once()
    {
        using var registry = new RecordedRegistry().Status(Index + "no/su/nosuchcrate", HttpStatusCode.Gone);
        using var client = Client(registry);

        var result = await new CargoSparseSource().ReadAsync(client, IndexUrl, "nosuchcrate", CancellationToken.None);

        registry.Requested.Should().Equal(Index + "no/su/nosuchcrate");
        result.Found.Should().BeFalse();
        result.Versions.Should().BeEmpty();
    }

    [Test]
    [Arguments("not json")]
    [Arguments("""{"name":"serde","vers":"1.0.1",""")]
    [Arguments("[1, 2]")]
    [Arguments("\"1.0.1\"")]
    [Arguments("""{"name":"serde","deps":[],"cksum":"00","features":{},"yanked":false}""")]
    [Arguments("""{"name":"serde","vers":101,"yanked":false}""")]
    [Arguments("""{"name":"serde","vers":"","yanked":false}""")]
    public async Task A_line_that_is_not_an_object_with_a_version_is_an_invalid_response(string line)
    {
        var body = "{\"name\":\"serde\",\"vers\":\"1.0.0\",\"deps\":[],\"cksum\":\"00\",\"features\":{},\"yanked\":false,\"links\":null}\n" + line + "\n";
        using var registry = new RecordedRegistry().Body(Index + "se/rd/serde", body, "text/plain");
        using var client = Client(registry);

        var read = () => new CargoSparseSource().ReadAsync(client, IndexUrl, "serde", CancellationToken.None);

        var thrown = await read.Should().ThrowAsync<FeedException>().WithMessage("*se/rd/serde line 2*");
        thrown.Which.Error.Should().Be(FeedError.InvalidResponse);
    }

    [Test]
    public async Task Crlf_line_endings_are_read_and_a_publish_time_that_is_not_a_time_is_a_warning()
    {
        var body = "{\"name\":\"cc\",\"vers\":\"1.0.0\",\"yanked\":false,\"pubtime\":null}\r\n\r\n"
            + "{\"name\":\"cc\",\"vers\":\"1.0.1\",\"yanked\":true,\"pubtime\":\"yesterday\"}\r\n";
        using var registry = new RecordedRegistry().Body(Index + "2/cc", body, "text/plain");
        using var client = Client(registry);

        var result = await new CargoSparseSource().ReadAsync(client, IndexUrl, "cc", CancellationToken.None);

        result.Versions.Should().Equal(
            new FeedVersion("1.0.0", FeedVersionState.Listed, null),
            new FeedVersion("1.0.1", FeedVersionState.Yanked, null));
        result.Warnings.Should().ContainSingle().Which.Should().Contain("1.0.1").And.Contain("\"yesterday\"");
    }

    [Test]
    public async Task A_registry_error_is_not_a_crate_that_is_not_found()
    {
        using var registry = new RecordedRegistry().Status(Index + "se/rd/serde", HttpStatusCode.ServiceUnavailable);
        using var client = Client(registry);

        var read = () => new CargoSparseSource().ReadAsync(client, IndexUrl, "serde", CancellationToken.None);

        (await read.Should().ThrowAsync<FeedException>()).Which.Error.Should().Be(FeedError.Unreachable);
        registry.Requested.Should().Equal(Index + "se/rd/serde");
    }

    [Test]
    public void The_feed_name_is_the_package_name()
    {
        new CargoSparseSource().FeedName("Serde_Json").Should().Be("Serde_Json");
    }

    private static FeedClient Client(RecordedRegistry registry) => new(FeedFetchPolicy.Permissive("versioneer-tests"), registry);
}
