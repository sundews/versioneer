// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedImportTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Npgsql;
using TUnit.Core;
using Versioneer.Development.Testing;
using Versioneer.Feeds;
using Versioneer.Feeds.Http;
using Versioneer.Server.Feeds;

/// <summary>
/// <c>versions:import</c> without versions: the server reads the feed through its fetch guard (ADR 0016), from a fake
/// npm registry and NuGet feed on a loopback port.
/// </summary>
public sealed class FeedImportTests
{
    /// <summary>The settings that let the server fetch from the fake registry: its loopback host, private addresses allowed.</summary>
    private static readonly string[] AllowLoopback = ["--Versioneer:Feeds:AllowedHosts:0=127.0.0.1", "--Versioneer:Feeds:AllowPrivateAddresses=true"];

    private FakeRegistry? registry;
    private ScratchDatabase? database;
    private ServerInstance? server;
    private string? admin;

    private FakeRegistry Registry => this.registry!;

    private ServerInstance Server => this.server!;

    [Before(Test)]
    public async Task InitializeAsync() => this.registry = await FakeRegistry.StartAsync();

    [After(Test)]
    public async Task DisposeAsync()
    {
        if (this.server != null)
        {
            await this.server.DisposeAsync();
            this.server = null;
        }

        if (this.database != null)
        {
            await this.database.DisposeAsync();
            this.database = null;
        }

        if (this.registry != null)
        {
            await this.registry.DisposeAsync();
            this.registry = null;
        }
    }

    [Test]
    [RequiresPostgres]
    public async Task Fetches_npm_versions_and_a_reimport_updates_their_states()
    {
        this.Registry.AddNpm("fetch-tool", "0.9.0", "1.0.0", "1.1.0", "2.0.0");
        this.Registry.SetNpmState("fetch-tool", "0.9.0", FeedVersionState.Unpublished);
        await this.StartAsync(AllowLoopback);

        var first = await this.ImportAsync("semver", "fetch-tool", "npm", this.Registry.NpmUrl);
        var statesBefore = await this.StatesAsync("semver", "fetch-tool");
        this.Registry.SetNpmState("fetch-tool", "2.0.0", FeedVersionState.Unpublished);
        this.Registry.AddNpm("fetch-tool", "2.1.0");
        var again = await this.ImportAsync("semver", "fetch-tool", "npm", this.Registry.NpmUrl);
        var statesAfter = await this.StatesAsync("semver", "fetch-tool");
        var lookup = await this.Server.SendAsync(HttpMethod.Get, "/v1/packages/semver/fetch-tool/versions/2.0.0");

        first.Status.Should().Be(200, first.Body.ToString());
        first.Body.GetProperty("imported").GetInt32().Should().Be(4);
        first.Body.GetProperty("alreadyKnown").GetInt32().Should().Be(0);
        first.Body.GetProperty("warnings").GetArrayLength().Should().Be(0);
        statesBefore.Should().BeEquivalentTo(new Dictionary<string, string> { ["0.9.0"] = "unpublished", ["1.0.0"] = "listed", ["1.1.0"] = "listed", ["2.0.0"] = "listed" });
        again.Status.Should().Be(200, again.Body.ToString());
        again.Body.GetProperty("imported").GetInt32().Should().Be(1, "only 2.1.0 is new");
        again.Body.GetProperty("alreadyKnown").GetInt32().Should().Be(4, "known versions count as known, changed or not");
        statesAfter["2.0.0"].Should().Be("unpublished", "the re-import takes the state the registry has now");
        statesAfter["2.1.0"].Should().Be("listed");
        lookup.Body.GetProperty("status").GetString().Should().Be("observed");
        lookup.Body.GetProperty("feeds").EnumerateArray().Select(x => x.GetString()).Should().Equal($"npm:{this.Registry.NpmUrl}/");
    }

    [Test]
    [RequiresPostgres]
    public async Task Fetches_nuget_states_and_keeps_them_with_a_warning_when_the_registration_fails()
    {
        this.Registry.AddNuGet("Fake.Feed.Pkg", "1.0.0", "1.0.1", "1.1.0");
        this.Registry.SetNuGetState("Fake.Feed.Pkg", "1.0.1", FeedVersionState.Unlisted);
        await this.StartAsync(AllowLoopback);

        var first = await this.ImportAsync("nuget", "Fake.Feed.Pkg", "nuget-v3", this.Registry.NuGetUrl);
        var publishedBefore = await this.PublishedAsync("nuget", "fake.feed.pkg");
        this.Registry.AddNuGet("Fake.Feed.Pkg", "1.2.0");
        this.Registry.FailRegistration = true;
        var again = await this.ImportAsync("nuget", "Fake.Feed.Pkg", "nuget-v3", this.Registry.NuGetUrl);
        var states = await this.StatesAsync("nuget", "fake.feed.pkg");
        var publishedAfter = await this.PublishedAsync("nuget", "fake.feed.pkg");

        first.Status.Should().Be(200, first.Body.ToString());
        first.Body.GetProperty("imported").GetInt32().Should().Be(3);
        first.Body.GetProperty("warnings").GetArrayLength().Should().Be(0);
        publishedBefore["1.0.0"].Should().Be(FakeRegistry.FirstPublished.UtcDateTime);
        again.Status.Should().Be(200, again.Body.ToString());
        again.Body.GetProperty("imported").GetInt32().Should().Be(1);
        again.Body.GetProperty("alreadyKnown").GetInt32().Should().Be(3);
        again.Body.GetProperty("warnings").EnumerateArray().Select(x => x.GetString()).Should().ContainSingle().Which.Should().Contain("registration");
        states.Should().BeEquivalentTo(
            new Dictionary<string, string> { ["1.0.0"] = "listed", ["1.0.1"] = "unlisted", ["1.1.0"] = "listed", ["1.2.0"] = "listed" },
            "states that couldn't be read don't overwrite known ones");
        publishedAfter["1.0.0"].Should().Be(FakeRegistry.FirstPublished.UtcDateTime, "nor do missing publish times");
        publishedAfter["1.2.0"].Should().BeNull();
    }

    [Test]
    [RequiresPostgres]
    public async Task Host_not_on_the_allow_list_is_not_allowed()
    {
        this.Registry.AddNpm("elsewhere", "1.0.0");
        await this.StartAsync(AllowLoopback);

        var result = await this.ImportAsync("semver", "elsewhere", "npm", this.Registry.NpmUrl.Replace("127.0.0.1", "localhost", StringComparison.Ordinal));

        result.Status.Should().Be(400, result.Body.ToString());
        Code(result.Body).Should().Be("FeedNotAllowed");
        result.Body.GetProperty("detail").GetString().Should().Contain("allow-list");
    }

    [Test]
    [RequiresPostgres]
    public async Task Default_allow_list_refuses_the_loopback_registry()
    {
        this.Registry.AddNpm("loopback-only", "1.0.0");
        await this.StartAsync("--Versioneer:Feeds:AllowPrivateAddresses=true");

        var result = await this.ImportAsync("semver", "loopback-only", "npm", this.Registry.NpmUrl);

        result.Status.Should().Be(400, result.Body.ToString());
        Code(result.Body).Should().Be("FeedNotAllowed");
    }

    [Test]
    [RequiresPostgres]
    public async Task Private_address_is_refused_unless_allowed_even_on_the_allow_list()
    {
        this.Registry.AddNpm("private-host", "1.0.0");
        await this.StartAsync("--Versioneer:Feeds:AllowedHosts:0=127.0.0.1");

        // https, so the address check at connecting is what refuses it, not the http rule.
        var https = await this.ImportAsync("semver", "private-host", "npm", this.Registry.NpmUrl.Replace("http://", "https://", StringComparison.Ordinal));
        var http = await this.ImportAsync("semver", "private-host", "npm", this.Registry.NpmUrl);

        https.Status.Should().Be(400, https.Body.ToString());
        Code(https.Body).Should().Be("FeedNotAllowed");
        https.Body.GetProperty("detail").GetString().Should().Contain("isn't public");
        http.Status.Should().Be(400);
        http.Body.GetProperty("detail").GetString().Should().Contain("http is only fetched from loopback addresses");
    }

    [Test]
    [RequiresPostgres]
    public async Task Package_the_feed_doesnt_know_is_not_found()
    {
        await this.StartAsync(AllowLoopback);

        var npm = await this.ImportAsync("semver", "not-there", "npm", this.Registry.NpmUrl);
        var nuget = await this.ImportAsync("nuget", "Not.There", "nuget-v3", this.Registry.NuGetUrl);

        npm.Status.Should().Be(404, npm.Body.ToString());
        Code(npm.Body).Should().Be("FeedPackageNotFound");
        nuget.Status.Should().Be(404, nuget.Body.ToString());
        Code(nuget.Body).Should().Be("FeedPackageNotFound");
    }

    [Test]
    [RequiresPostgres]
    public async Task Registry_error_is_unavailable()
    {
        this.Registry.AddNpm("broken", "1.0.0");
        this.Registry.FailAll = true;
        await this.StartAsync(AllowLoopback);

        var result = await this.ImportAsync("semver", "broken", "npm", this.Registry.NpmUrl);

        result.Status.Should().Be(502, result.Body.ToString());
        Code(result.Body).Should().Be("FeedUnavailable");
    }

    [Test]
    [RequiresPostgres]
    public async Task Sources_that_dont_fit_or_cant_be_fetched_are_rejected()
    {
        await this.StartAsync(AllowLoopback);

        var mismatched = await this.ImportAsync("semver", "x", "nuget-v3", this.Registry.NuGetUrl);
        var unsupported = await this.ImportAsync("semver", "x", "pypi-simple", "https://pypi.org/simple/");
        var unknown = await this.ImportAsync("semver", "x", "svn", null);
        var badUrl = await this.ImportAsync("semver", "x", "npm", "ftp://registry.example.com/");
        var git = await this.ImportAsync("semver", "x", "git", null);
        var gitWithVersions = await this.Server.SendAsync(
            HttpMethod.Post,
            "/v1/packages/semver/x/versions:import",
            new JsonObject { ["source"] = new JsonObject { ["type"] = "git" }, ["versions"] = new JsonArray(new JsonObject { ["version"] = "1.0.0" }) },
            this.admin);

        foreach (var (status, body) in new[] { mismatched, unsupported, unknown, badUrl, git })
        {
            status.Should().Be(400, body.ToString());
            Code(body).Should().Be("InvalidRequest");
        }

        mismatched.Body.GetProperty("detail").GetString().Should().Contain("semver");
        unsupported.Body.GetProperty("detail").GetString().Should().Contain("aren't supported yet");
        git.Body.GetProperty("detail").GetString().Should().Contain("send 'versions'");
        gitWithVersions.Status.Should().Be(200, gitWithVersions.Body.ToString());
        gitWithVersions.Body.GetProperty("warnings").ValueKind.Should().Be(JsonValueKind.Null, "the server read nothing itself");
    }

    [Test]
    public void Settings_default_to_the_public_registries()
    {
        var settings = FeedSettings.From(Configuration());

        settings.AllowedHosts.Should().Equal(FeedFetchPolicy.PublicRegistries);
        settings.AllowPrivateAddresses.Should().BeFalse();
        settings.Timeout.Should().Be(TimeSpan.FromSeconds(30));
        settings.MaxResponseBytes.Should().Be(32L * 1024 * 1024);
    }

    [Test]
    public void Settings_are_read_and_bad_values_name_their_key()
    {
        var settings = FeedSettings.From(Configuration(
            ("AllowedHosts:0", "nuget.example.com"),
            ("AllowedHosts:1", "*.registry.example.com"),
            ("AllowedHosts:2", string.Empty),
            ("AllowPrivateAddresses", "true"),
            ("TimeoutSeconds", "5"),
            ("MaxResponseMegabytes", "64")));
        var badHost = () => FeedSettings.From(Configuration(("AllowedHosts:0", "https://nuget.example.com/")));
        var badBool = () => FeedSettings.From(Configuration(("AllowPrivateAddresses", "maybe")));
        var badTimeout = () => FeedSettings.From(Configuration(("TimeoutSeconds", "0")));
        var badSize = () => FeedSettings.From(Configuration(("MaxResponseMegabytes", "lots")));

        settings.AllowedHosts.Should().Equal("nuget.example.com", "*.registry.example.com");
        settings.AllowPrivateAddresses.Should().BeTrue();
        settings.Timeout.Should().Be(TimeSpan.FromSeconds(5));
        settings.MaxResponseBytes.Should().Be(64L * 1024 * 1024);
        badHost.Should().Throw<InvalidOperationException>().WithMessage("*Versioneer:Feeds:AllowedHosts:0*");
        badBool.Should().Throw<InvalidOperationException>().WithMessage("*Versioneer:Feeds:AllowPrivateAddresses*");
        badTimeout.Should().Throw<InvalidOperationException>().WithMessage("*Versioneer:Feeds:TimeoutSeconds*");
        badSize.Should().Throw<InvalidOperationException>().WithMessage("*Versioneer:Feeds:MaxResponseMegabytes*");
    }

    private static string? Code(JsonElement body) => body.TryGetProperty("code", out var code) ? code.GetString() : null;

    private static IConfiguration Configuration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(x => new KeyValuePair<string, string?>($"{FeedSettings.Section}:{x.Key}", x.Value)))
            .Build();

    private async Task StartAsync(params string[] args)
    {
        this.database = await ScratchDatabase.CreateAsync();
        this.server = await ServerInstance.StartAsync(this.database.ConnectionString, false, args);
        this.admin = await this.Server.AdminTokenAsync();
    }

    private Task<(int Status, JsonElement Body)> ImportAsync(string ecosystem, string name, string type, string? url) =>
        this.Server.SendAsync(
            HttpMethod.Post,
            $"/v1/packages/{ecosystem}/{name}/versions:import",
            new JsonObject { ["source"] = new JsonObject { ["type"] = type, ["url"] = url } },
            this.admin);

    /// <summary>Reads the states of a package's observations, by full version.</summary>
    private async Task<Dictionary<string, string>> StatesAsync(string ecosystem, string normalizedName) =>
        (await this.ObservationsAsync(ecosystem, normalizedName)).ToDictionary(x => x.Version, x => x.State, StringComparer.Ordinal);

    /// <summary>Reads the publish times of a package's observations, by full version.</summary>
    private async Task<Dictionary<string, DateTime?>> PublishedAsync(string ecosystem, string normalizedName) =>
        (await this.ObservationsAsync(ecosystem, normalizedName)).ToDictionary(x => x.Version, x => x.PublishedAt, StringComparer.Ordinal);

    private async Task<List<(string Version, string State, DateTime? PublishedAt)>> ObservationsAsync(string ecosystem, string normalizedName)
    {
        await using var dataSource = this.database!.CreateDataSource();
        await using var command = dataSource.CreateCommand(
            """
            select o.full_version, o.state, o.published_at
            from observations o join packages p on p.id = o.package_id
            where p.ecosystem = $1 and p.normalized_name = $2
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = ecosystem });
        command.Parameters.Add(new NpgsqlParameter { Value = normalizedName });
        var result = new List<(string, string, DateTime?)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetDateTime(2)));
        }

        return result;
    }
}
