// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedEndpointTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Core;
using Versioneer.Development.Testing;
using Versioneer.Domain.Allocation;
using Versioneer.Server.Feeds;

/// <summary>
/// Expected feeds over the API (ADR 0017): <c>PUT/GET …/feeds</c>, <c>…/feeds:sync</c>, the import when a package is
/// created by its first <c>next</c>, re-bumps that follow the expected feeds, and the lookup of a version never seen.
/// </summary>
public sealed class FeedEndpointTests
{
    [Test]
    [RequiresPostgres]
    public async Task Put_creates_the_package_and_stores_the_feeds_in_canonical_form()
    {
        await using var context = await FeedTestContext.StartAsync();
        var url = context.Registry.NuGetUrl;

        var put = await context.PutFeedsAsync(
            "nuget/Feed.Pkg",
            Feed("nuget-v3", url),
            Feed("nuget-v3", url, "FEED.PKG", "production"),
            Feed("nuget-v3"),
            Feed("nuget-v3", "https://nuget.example.com/v3/index.json", " Other.Name ", "production", "production", "test"));
        var get = await context.SendAsync(HttpMethod.Get, "/v1/packages/nuget/feed.pkg/feeds", asAdmin: false);
        var package = await context.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Feed.Pkg", asAdmin: false);

        put.Status.Should().Be(200, put.Body.ToString());
        Feeds(put.Body).Should().BeEquivalentTo(new (string Type, string Url, string? Name, string? Stages, string Feed)[]
        {
            ("nuget-v3", url, null, null, $"nuget-v3:{url}"),
            ("nuget-v3", "https://api.nuget.org/v3/index.json", null, null, "nuget-v3:https://api.nuget.org/v3/index.json"),
            ("nuget-v3", "https://nuget.example.com/v3/index.json", "Other.Name", "production,test", "nuget-v3:https://nuget.example.com/v3/index.json#Other.Name"),
        });
        get.Status.Should().Be(200, get.Body.ToString());
        Feeds(get.Body).Should().BeEquivalentTo(Feeds(put.Body));
        package.Status.Should().Be(200, "PUT created the package");
    }

    [Test]
    [RequiresPostgres]
    public async Task Put_with_an_empty_list_removes_the_feeds()
    {
        await using var context = await FeedTestContext.StartAsync();
        await context.PutFeedsAsync("semver/clear-me", Feed("npm", context.Registry.NpmUrl));

        var cleared = await context.PutFeedsAsync("semver/clear-me");
        var get = await context.SendAsync(HttpMethod.Get, "/v1/packages/semver/clear-me/feeds");
        var hasFeed = await context.ScalarAsync<bool>("select has_expected_feed from packages where normalized_name = 'clear-me'");

        cleared.Status.Should().Be(200, cleared.Body.ToString());
        cleared.Body.GetArrayLength().Should().Be(0);
        get.Body.GetArrayLength().Should().Be(0);
        hasFeed.Should().BeFalse();
    }

    [Test]
    [RequiresPostgres]
    public async Task Invalid_feeds_and_callers_are_rejected()
    {
        await using var context = await FeedTestContext.StartAsync();

        var git = await context.PutFeedsAsync("semver/bad-feeds", Feed("git"));
        var mismatched = await context.PutFeedsAsync("semver/bad-feeds", Feed("nuget-v3"));
        var unsupported = await context.PutFeedsAsync("semver/bad-feeds", Feed("pypi-simple"));
        var noType = await context.PutFeedsAsync("semver/bad-feeds", new JsonObject { ["url"] = "https://registry.npmjs.org/" });
        var badUrl = await context.PutFeedsAsync("semver/bad-feeds", Feed("npm", "ftp://registry.example.com/"));
        var credentials = await context.PutFeedsAsync("semver/bad-feeds", Feed("npm", "https://user:secret@registry.example.com/"));
        var noStages = await context.PutFeedsAsync("semver/bad-feeds", new JsonObject { ["type"] = "npm", ["stages"] = new JsonArray() });
        var noList = await context.SendAsync(HttpMethod.Put, "/v1/packages/semver/bad-feeds/feeds", new JsonObject());
        var anonymous = await context.SendAsync(HttpMethod.Put, "/v1/packages/semver/bad-feeds/feeds", new JsonObject { ["feeds"] = new JsonArray() }, asAdmin: false);

        // 22 entries, one of them given twice: 21 feeds once merged, one more than a package may have.
        var tooMany = await context.PutFeedsAsync(
            "semver/bad-feeds",
            [.. Enumerable.Range(0, 21).Select(i => Feed("npm", $"https://registry{i}.example.com/")), Feed("npm", "https://registry0.example.com/", null, "production")]);
        var twentyMerged = await context.PutFeedsAsync(
            "semver/twenty-feeds",
            [.. Enumerable.Range(0, 20).Select(i => Feed("npm", $"https://registry{i}.example.com/")), Feed("npm", "https://registry0.example.com/")]);
        var missing = await context.SendAsync(HttpMethod.Get, "/v1/packages/semver/bad-feeds/feeds");

        foreach (var (status, body) in new[] { git, mismatched, unsupported, noType, badUrl, credentials, noStages, noList, tooMany })
        {
            status.Should().Be(400, body.ToString());
            Code(body).Should().Be("InvalidRequest");
        }

        git.Body.GetProperty("detail").GetString().Should().Contain("isn't a feed");
        mismatched.Body.GetProperty("detail").GetString().Should().Contain("semver");
        tooMany.Body.GetProperty("detail").GetString().Should().Contain("at most 20");
        twentyMerged.Status.Should().Be(200, "a feed given twice counts once");
        twentyMerged.Body.GetArrayLength().Should().Be(20);
        anonymous.Status.Should().Be(401);
        missing.Status.Should().Be(404, "invalid requests don't create the package");
        Code(missing.Body).Should().Be("PackageNotFound");
    }

    [Test]
    [RequiresPostgres]
    public async Task Feeds_of_a_private_package_need_read_access()
    {
        await using var context = await FeedTestContext.StartAsync();
        await context.SendAsync(HttpMethod.Post, "/v1/packages/nuget/Private.Feeds", new JsonObject { ["scheme"] = "three-part", ["isPrivate"] = true });
        await context.PutFeedsAsync("nuget/Private.Feeds", Feed("nuget-v3"));

        var anonymous = await context.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Private.Feeds/feeds", asAdmin: false);
        var admin = await context.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Private.Feeds/feeds");

        anonymous.Status.Should().Be(404);
        Code(anonymous.Body).Should().Be("PackageNotFound");
        admin.Status.Should().Be(200);
        admin.Body.GetArrayLength().Should().Be(1);
    }

    [Test]
    [RequiresPostgres]
    public async Task Sync_reads_every_feed_and_versions_pushed_elsewhere_raise_the_counter()
    {
        await using var context = await FeedTestContext.StartAsync();
        var registry = context.Registry;
        registry.AddNpm("sync-tool", "1.0.0", "1.1.0");
        var refused = registry.NpmUrl.Replace("127.0.0.1", "localhost", StringComparison.Ordinal);
        await context.PutFeedsAsync("semver/sync-tool", Feed("npm", registry.NpmUrl), Feed("npm", refused));

        var first = await context.SyncAsync("semver/sync-tool");
        var afterSync = await context.NextAsync("semver/sync-tool", "1.1");
        registry.AddNpm("sync-tool", "1.1.5");
        var second = await context.SyncAsync("semver/sync-tool");
        var afterPush = await context.NextAsync("semver/sync-tool", "1.1");
        var missing = await context.SyncAsync("semver/no-such-tool");
        var anonymous = await context.SendAsync(HttpMethod.Post, "/v1/packages/semver/sync-tool/feeds:sync", asAdmin: false);

        first.Status.Should().Be(200, first.Body.ToString());
        var feeds = first.Body.GetProperty("feeds").EnumerateArray().ToDictionary(x => x.GetProperty("feed").GetString()!);
        var read = feeds[$"npm:{registry.NpmUrl}/"];
        read.GetProperty("found").GetBoolean().Should().BeTrue();
        read.GetProperty("versions").GetInt32().Should().Be(2);
        read.GetProperty("imported").GetInt32().Should().Be(2);
        read.GetProperty("error").ValueKind.Should().Be(JsonValueKind.Null);
        var unread = feeds[$"npm:{refused}/"];
        unread.GetProperty("found").GetBoolean().Should().BeFalse();
        unread.GetProperty("versions").GetInt32().Should().Be(0);
        unread.GetProperty("error").GetString().Should().Contain("allow-list");
        first.Body.GetProperty("seen").GetInt32().Should().Be(0);
        afterSync.Should().Be("1.1.1", "1.1.0 is on the feed");
        second.Body.GetProperty("feeds").EnumerateArray().First(x => x.GetProperty("found").GetBoolean()).GetProperty("imported").GetInt32().Should().Be(1);
        afterPush.Should().Be("1.1.6", "1.1.5 was pushed outside Versioneer");
        missing.Status.Should().Be(404);
        Code(missing.Body).Should().Be("PackageNotFound");
        anonymous.Status.Should().Be(401);
    }

    [Test]
    [RequiresPostgres]
    public async Task Sync_marks_allocations_seen_a_gap_included()
    {
        await using var context = await FeedTestContext.StartAsync();
        var registry = context.Registry;
        registry.AddNpm("gap-tool", "0.1.0");
        await context.PutFeedsAsync("semver/gap-tool", Feed("npm", registry.NpmUrl));
        await context.NextAsync("semver/gap-tool", "1.0");
        await context.NextAsync("semver/gap-tool", "1.0");
        var (gapId, _, _, _) = await context.AllocationAsync("gap-tool", "1.0.0");
        await context.ExecuteAsync("update allocations set feed_status = 'gap' where id = $1", gapId);
        registry.AddNpm("gap-tool", "1.0.0", "1.0.1");

        var sync = await context.SyncAsync("semver/gap-tool");
        var gap = await context.SendAsync(HttpMethod.Get, "/v1/packages/semver/gap-tool/versions/1.0.0");
        var allocated = await context.SendAsync(HttpMethod.Get, "/v1/packages/semver/gap-tool/versions/1.0.1");

        sync.Body.GetProperty("seen").GetInt32().Should().Be(2);
        gap.Body.GetProperty("status").GetString().Should().Be("seen");
        allocated.Body.GetProperty("status").GetString().Should().Be("seen");
        allocated.Body.GetProperty("feeds").EnumerateArray().Select(x => x.GetString()).Should().Equal($"npm:{registry.NpmUrl}/");
    }

    [Test]
    [RequiresPostgres]
    public async Task Version_never_seen_is_not_found()
    {
        await using var context = await FeedTestContext.StartAsync();
        await context.NextAsync("semver/lookup-tool", "2.0");
        await context.SendAsync(
            HttpMethod.Post,
            "/v1/packages/semver/lookup-tool/versions:import",
            new JsonObject { ["source"] = new JsonObject { ["type"] = "git" }, ["versions"] = new JsonArray(new JsonObject { ["version"] = "1.5.0" }) });

        var allocated = await context.SendAsync(HttpMethod.Get, "/v1/packages/semver/lookup-tool/versions/2.0.0", asAdmin: false);
        var observed = await context.SendAsync(HttpMethod.Get, "/v1/packages/semver/lookup-tool/versions/1.5.0", asAdmin: false);
        var never = await context.SendAsync(HttpMethod.Get, "/v1/packages/semver/lookup-tool/versions/9.9.9", asAdmin: false);

        allocated.Status.Should().Be(200);
        allocated.Body.GetProperty("status").GetString().Should().Be("allocated");
        observed.Status.Should().Be(200);
        observed.Body.GetProperty("status").GetString().Should().Be("observed");
        never.Status.Should().Be(404, never.Body.ToString());
        Code(never.Body).Should().Be("VersionNotFound");
    }

    [Test]
    [RequiresPostgres]
    public async Task Repeated_bump_continues_its_line_until_the_line_is_on_an_expected_feed()
    {
        await using var context = await FeedTestContext.StartAsync();
        var registry = context.Registry;
        registry.AddNpm("rebump-tool", "0.1.0");
        await context.PutFeedsAsync("semver/rebump-tool", Feed("npm", registry.NpmUrl));

        // The feed has seen the package (0.1.0), so repeated bumps follow it rather than the 24-hour rule.
        await context.SyncAsync("semver/rebump-tool");

        var first = await context.NextAsync("semver/rebump-tool", "1.0");
        var bumped = await context.NextAsync("semver/rebump-tool", null, "minor");
        await context.ExecuteAsync("update packages set last_bump_at = last_bump_at - interval '25 hours' where normalized_name = 'rebump-tool'");
        var retried = await context.NextAsync("semver/rebump-tool", null, "minor");
        await context.SendAsync(
            HttpMethod.Post,
            "/v1/packages/semver/rebump-tool/versions:import",
            new JsonObject { ["source"] = new JsonObject { ["type"] = "git" }, ["versions"] = new JsonArray(new JsonObject { ["version"] = "1.1.0" }) });
        var afterGitTag = await context.NextAsync("semver/rebump-tool", null, "minor");
        registry.AddNpm("rebump-tool", "1.1.0");
        await context.SyncAsync("semver/rebump-tool");
        var afterPublish = await context.NextAsync("semver/rebump-tool", null, "minor");

        first.Should().Be("1.0.0");
        bumped.Should().Be("1.1.0");
        retried.Should().Be("1.1.1", "nothing in 1.1 is on the expected feed, so the bump is a retry, 25 hours later too");
        afterGitTag.Should().Be("1.1.2", "a git tag isn't an expected feed");
        afterPublish.Should().Be("1.2.0", "1.1.0 is on the expected feed now");
    }

    [Test]
    [RequiresPostgres]
    public async Task Repeated_bump_of_a_package_its_feed_never_saw_follows_the_24_hour_rule()
    {
        await using var context = await FeedTestContext.StartAsync();
        await context.PutFeedsAsync("semver/unseen-tool", Feed("npm", context.Registry.NpmUrl));

        await context.NextAsync("semver/unseen-tool", "1.0");
        var bumped = await context.NextAsync("semver/unseen-tool", null, "minor");
        var retried = await context.NextAsync("semver/unseen-tool", null, "minor");
        await context.ExecuteAsync("update packages set last_bump_at = last_bump_at - interval '25 hours' where normalized_name = 'unseen-tool'");
        var dayLater = await context.NextAsync("semver/unseen-tool", null, "minor");

        bumped.Should().Be("1.1.0");
        retried.Should().Be("1.1.1", "within 24 hours a repeated bump continues the line");
        dayLater.Should().Be("1.2.0", "the feed has never seen a version of the package, so it says nothing about 1.1");
    }

    [Test]
    [RequiresPostgres]
    public async Task First_next_creates_the_package_with_its_default_feed_and_imports_it()
    {
        await using var context = await FeedTestContext.StartAsync(registry =>
            ["--Versioneer:Feeds:DefaultExpectedFeeds=true", $"--Versioneer:Feeds:DefaultNuGetFeedUrl={registry.NuGetUrl}"]);
        var registry = context.Registry;
        registry.AddNuGet("Imported.Pkg", "1.0.0", "1.0.1", "1.0.2");

        var next = await context.NextAsync("nuget/Imported.Pkg", "1.0");
        var feeds = await context.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Imported.Pkg/feeds");
        var checks = await context.JobsAsync("check");
        var semver = await context.NextAsync("semver/no-default", "1.0");
        var semverFeeds = await context.SendAsync(HttpMethod.Get, "/v1/packages/semver/no-default/feeds");

        next.Should().Be("1.0.3", "the registry's versions were imported before the first allocation");
        Feeds(feeds.Body).Should().Equal(("nuget-v3", registry.NuGetUrl, null, null, $"nuget-v3:{registry.NuGetUrl}"));
        checks.Should().ContainSingle("the allocation has an expected feed, so it is checked");
        semver.Should().Be("1.0.0");
        semverFeeds.Body.GetArrayLength().Should().Be(0, "only nuget has a default feed");
    }

    [Test]
    [RequiresPostgres]
    public async Task First_record_imports_too_and_a_failed_import_queues_a_sync()
    {
        await using var context = await FeedTestContext.StartAsync(registry =>
            ["--Versioneer:Feeds:DefaultExpectedFeeds=true", $"--Versioneer:Feeds:DefaultNuGetFeedUrl={registry.NuGetUrl}"]);
        var registry = context.Registry;
        registry.AddNuGet("Recorded.Pkg", "2.0.0");

        var duplicate = await context.SendAsync(HttpMethod.Post, "/v1/packages/nuget/Recorded.Pkg/versions:record", new JsonObject { ["version"] = "2.0.0", ["scheme"] = "three-part" });
        registry.FailAll = true;
        var failing = await context.NextAsync("nuget/Failing.Pkg", "1.0");
        var syncs = await context.JobsAsync("sync");
        var failingId = await context.ScalarAsync<long>("select id from packages where normalized_name = 'failing.pkg'");
        registry.FailAll = false;
        registry.AddNuGet("Failing.Pkg", "1.0.0");
        await context.RunJobsAsync();
        var afterWorker = await context.JobsAsync("sync");

        duplicate.Status.Should().Be(409, "2.0.0 is on the registry already");
        Code(duplicate.Body).Should().Be("VersionExists");
        failing.Should().Be("1.0.0", "the allocation goes ahead when the feed can't be read");
        syncs.Should().ContainSingle("the import job of the package whose import failed stays queued");
        syncs[0].PackageId.Should().Be(failingId);
        syncs[0].Key.Should().Be($"import:{failingId}");
        afterWorker.Should().NotContain(x => x.Key != null && x.Key.StartsWith("import:", StringComparison.Ordinal), "the worker ran the import and deleted it");
    }

    [Test]
    [RequiresPostgres]
    public async Task Import_job_protects_every_request_until_a_sync_succeeds()
    {
        await using var context = await FeedTestContext.StartAsync(registry =>
            ["--Versioneer:Feeds:DefaultExpectedFeeds=true", $"--Versioneer:Feeds:DefaultNuGetFeedUrl={registry.NuGetUrl}"]);
        var registry = context.Registry;
        registry.AddNuGet("Guarded.Pkg", "1.0.0");
        registry.FailAll = true;

        var first = await context.NextAsync("nuget/Guarded.Pkg", "1.0");
        var stillDown = await context.NextAsync("nuget/Guarded.Pkg", "1.0");
        var whileDown = await context.JobsAsync("sync");
        registry.FailAll = false;
        registry.AddNuGet("Guarded.Pkg", "1.0.5");
        var afterRecovery = await context.NextAsync("nuget/Guarded.Pkg", "1.0");
        var afterImport = await context.JobsAsync("sync");
        registry.AddNuGet("Guarded.Pkg", "1.0.9");
        var later = await context.NextAsync("nuget/Guarded.Pkg", "1.0");

        first.Should().Be("1.0.0", "the feed can't be read, so the allocation goes ahead");
        stillDown.Should().Be("1.0.1");
        whileDown.Should().ContainSingle().Which.Key.Should().StartWith("import:", "a failed import leaves its job for the next request");
        afterRecovery.Should().Be("1.0.6", "the request that came after the feed recovered ran the import first");
        afterImport.Should().BeEmpty("the import succeeded and its job is deleted");
        later.Should().Be("1.0.7", "once imported, requests no longer read the feed; the daily sync does");
    }

    [Test]
    [RequiresPostgres]
    public async Task Import_before_allocating_is_not_stopped_by_a_request_that_goes_away()
    {
        await using var context = await FeedTestContext.StartAsync(registry =>
            ["--Versioneer:Feeds:DefaultExpectedFeeds=true", $"--Versioneer:Feeds:DefaultNuGetFeedUrl={registry.NuGetUrl}"]);
        var registry = context.Registry;
        registry.AddNuGet("Aborted.Pkg", "3.0.0", "3.0.1");
        registry.Delay = TimeSpan.FromSeconds(1);
        var watcher = context.Server.Services.GetRequiredService<FeedWatcher>();
        using var request = new CancellationTokenSource();

        var import = watcher.ImportBeforeAllocatingAsync(new PackageKey("nuget", "Aborted.Pkg", "aborted.pkg"), null, "test", request.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        await request.CancelAsync();
        await import;
        registry.Delay = TimeSpan.Zero;
        var observations = await context.ScalarAsync<long>("select count(*) from observations o join packages p on p.id = o.package_id where p.normalized_name = 'aborted.pkg'");
        var jobs = await context.JobsAsync("sync");

        observations.Should().Be(2, "the sync finished although the request went away");
        jobs.Should().BeEmpty("the import succeeded, so its job is deleted");
    }

    [Test]
    [RequiresPostgres]
    public async Task Every_way_of_creating_a_package_gives_it_its_default_feed()
    {
        await using var context = await FeedTestContext.StartAsync(registry =>
            ["--Versioneer:Feeds:DefaultExpectedFeeds=true", $"--Versioneer:Feeds:DefaultNuGetFeedUrl={registry.NuGetUrl}"]);
        var registry = context.Registry;
        var defaultFeed = ("nuget-v3", registry.NuGetUrl, (string?)null, (string?)null, $"nuget-v3:{registry.NuGetUrl}");
        registry.AddNuGet("Posted.Pkg", "1.0.0", "1.0.1");
        var gitImport = new JsonObject { ["source"] = new JsonObject { ["type"] = "git" }, ["versions"] = new JsonArray(new JsonObject { ["version"] = "0.5.0" }) };

        var posted = await context.SendAsync(HttpMethod.Post, "/v1/packages/nuget/Posted.Pkg", new JsonObject { ["scheme"] = "three-part" });
        var postedFeeds = await context.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Posted.Pkg/feeds");
        var postedJobs = await context.JobsAsync("sync");
        var postedNext = await context.NextAsync("nuget/Posted.Pkg", "1.0");
        var imported = await context.SendAsync(HttpMethod.Post, "/v1/packages/nuget/Imported.New/versions:import", gitImport);
        var importedFeeds = await context.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Imported.New/feeds");
        var importedJobs = await context.JobsAsync("sync");
        await context.PutFeedsAsync("nuget/Imported.Existing");
        var importedExisting = await context.SendAsync(HttpMethod.Post, "/v1/packages/nuget/Imported.Existing/versions:import", gitImport);
        var existingFeeds = await context.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Imported.Existing/feeds");
        var put = await context.PutFeedsAsync("nuget/Put.Pkg", Feed("nuget-v3", "https://nuget.example.com/v3/index.json"));

        posted.Status.Should().Be(201, posted.Body.ToString());
        Feeds(postedFeeds.Body).Should().Equal(defaultFeed);
        postedJobs.Should().ContainSingle().Which.Key.Should().StartWith("import:", "its import is queued with it");
        postedNext.Should().Be("1.0.2", "the first next ran the import");
        imported.Status.Should().Be(200, imported.Body.ToString());
        Feeds(importedFeeds.Body).Should().Equal(defaultFeed);
        importedJobs.Where(x => x.Key != null && x.Key.StartsWith("import:", StringComparison.Ordinal)).Should().HaveCount(1, "the new package's import is queued with it, Posted.Pkg's ran on its first next");
        importedExisting.Status.Should().Be(200, importedExisting.Body.ToString());
        existingFeeds.Body.GetArrayLength().Should().Be(0, "the package existed before the import");
        Feeds(put.Body).Should().Equal(("nuget-v3", "https://nuget.example.com/v3/index.json", null, null, "nuget-v3:https://nuget.example.com/v3/index.json"));
    }

    [Test]
    [RequiresPostgres]
    public async Task Latest_seen_counts_only_versions_on_an_expected_feed()
    {
        await using var context = await FeedTestContext.StartAsync();
        var registry = context.Registry;
        registry.AddNpm("latest-tool", "1.0.0");
        await context.PutFeedsAsync("semver/latest-tool", Feed("npm", registry.NpmUrl));
        await context.SyncAsync("semver/latest-tool");
        await context.SendAsync(
            HttpMethod.Post,
            "/v1/packages/semver/latest-tool/versions:import",
            new JsonObject { ["source"] = new JsonObject { ["type"] = "git" }, ["versions"] = new JsonArray(new JsonObject { ["version"] = "3.0.0" }) });

        var seen = await context.SendAsync(HttpMethod.Get, "/v1/packages/semver/latest-tool/versions/latest?status=seen", asAdmin: false);
        var any = await context.SendAsync(HttpMethod.Get, "/v1/packages/semver/latest-tool/versions/latest", asAdmin: false);

        seen.Status.Should().Be(200, seen.Body.ToString());
        seen.Body.GetProperty("version").GetString().Should().Be("1.0.0", "a git tag isn't an expected feed");
        any.Body.GetProperty("version").GetString().Should().Be("3.0.0");
    }

    [Test]
    [RequiresPostgres]
    public async Task Default_feed_needs_its_host_on_the_allow_list()
    {
        // The allow-list has only the fake registry's host, not api.nuget.org.
        await using var context = await FeedTestContext.StartAsync(_ => ["--Versioneer:Feeds:DefaultExpectedFeeds=true"]);

        var next = await context.NextAsync("nuget/No.Default", "1.0");
        var feeds = await context.SendAsync(HttpMethod.Get, "/v1/packages/nuget/No.Default/feeds");

        next.Should().Be("1.0.0");
        feeds.Body.GetArrayLength().Should().Be(0);
    }

    private static JsonObject Feed(string type, string? url = null, string? name = null, params string[] stages)
    {
        var feed = new JsonObject { ["type"] = type };
        if (url != null)
        {
            feed["url"] = url;
        }

        if (name != null)
        {
            feed["name"] = name;
        }

        if (stages.Length > 0)
        {
            feed["stages"] = new JsonArray([.. stages.Select(x => (JsonNode)x)]);
        }

        return feed;
    }

    private static (string Type, string Url, string? Name, string? Stages, string Feed)[] Feeds(JsonElement body) =>
    [
        .. body.EnumerateArray().Select(x => (
            x.GetProperty("type").GetString()!,
            x.GetProperty("url").GetString()!,
            x.GetProperty("name").GetString(),
            x.GetProperty("stages").ValueKind == JsonValueKind.Null ? null : string.Join(",", x.GetProperty("stages").EnumerateArray().Select(s => s.GetString()).Order(StringComparer.Ordinal)),
            x.GetProperty("feed").GetString()!)),
    ];

    private static string? Code(JsonElement body) => body.TryGetProperty("code", out var code) ? code.GetString() : null;
}
