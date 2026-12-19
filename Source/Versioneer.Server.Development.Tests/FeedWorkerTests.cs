// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedWorkerTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Core;
using Versioneer.Development.Testing;
using Versioneer.Infrastructure.Feeds;
using Versioneer.Server.Feeds;

/// <summary>
/// The feed worker's jobs (ADR 0017), run step by step with the worker disabled: the checks after an allocation, and
/// the daily sync. Time is moved with SQL on the scratch database: jobs made due, allocations made older.
/// </summary>
public sealed class FeedWorkerTests
{
    [Test]
    [RequiresPostgres]
    public async Task Check_marks_the_allocation_seen_when_the_feed_has_it()
    {
        await using var context = await FeedTestContext.StartAsync();
        await context.PutFeedsAsync("nuget/Check.Seen", NuGetFeed(context.Registry.NuGetUrl));
        await context.NextAsync("nuget/Check.Seen", "1.0");
        var (_, _, createdAt, _) = await context.AllocationAsync("check.seen", "1.0.0");
        var queued = await context.JobsAsync("check");
        context.Registry.AddNuGet("Check.Seen", "1.0.0");
        await context.MakeDueAsync("check");

        await context.RunJobsAsync();
        var allocation = await context.AllocationAsync("check.seen", "1.0.0");
        var lookup = await context.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Check.Seen/versions/1.0.0");

        queued.Should().ContainSingle();
        queued[0].RunAt.Should().Be(createdAt.AddMinutes(1), "the first check is due a minute after the allocation");
        allocation.Status.Should().Be("seen");
        lookup.Body.GetProperty("status").GetString().Should().Be("seen");
        (await context.JobsAsync("check")).Should().BeEmpty("the checks are over");
    }

    [Test]
    [RequiresPostgres]
    public async Task Check_follows_the_timetable_and_ends_in_a_gap()
    {
        await using var context = await FeedTestContext.StartAsync();
        context.Registry.AddNuGet("Check.Later", "0.9.0");
        await context.PutFeedsAsync("nuget/Check.Later", NuGetFeed(context.Registry.NuGetUrl));
        await context.NextAsync("nuget/Check.Later", "1.0");
        var (id, _, _, _) = await context.AllocationAsync("check.later", "1.0.0");

        await context.MakeDueAsync("check");
        await context.RunJobsAsync();
        var first = await context.AllocationAsync("check.later", "1.0.0");
        var afterFirst = (await context.JobsAsync("check")).Single();

        await context.AgeAsync(id, TimeSpan.FromMinutes(20));
        await context.MakeDueAsync("check");
        await context.RunJobsAsync();
        var aged = await context.AllocationAsync("check.later", "1.0.0");
        var afterAged = (await context.JobsAsync("check")).Single();

        await context.AgeAsync(id, TimeSpan.FromHours(24));
        await context.MakeDueAsync("check");
        await context.RunJobsAsync();
        var last = await context.AllocationAsync("check.later", "1.0.0");

        first.Status.Should().Be("allocated");
        first.CheckedAt.Should().NotBeNull("the feed was read");
        afterFirst.RunAt.Should().Be(first.CreatedAt.AddMinutes(5));
        afterFirst.Attempts.Should().Be(0, "a planned check isn't a retry");
        aged.Status.Should().Be("allocated");
        afterAged.RunAt.Should().Be(aged.CreatedAt.AddHours(1), "20 minutes after the allocation, the next check is at 1 hour");
        last.Status.Should().Be("gap", "a feed could be read, and the version isn't on it after 24 hours");
        (await context.JobsAsync("check")).Should().BeEmpty();
    }

    [Test]
    [RequiresPostgres]
    public async Task Check_of_feeds_that_can_never_be_read_is_unknown_at_once()
    {
        await using var context = await FeedTestContext.StartAsync();
        var registry = context.Registry;
        var notAllowed = registry.NuGetUrl.Replace("127.0.0.1", "localhost", StringComparison.Ordinal);
        await context.PutFeedsAsync("nuget/Check.Refused", NuGetFeed(notAllowed));
        await context.PutFeedsAsync("nuget/Check.Credentials", NuGetFeed(registry.NuGetUrl));
        await context.NextAsync("nuget/Check.Refused", "1.0");
        await context.NextAsync("nuget/Check.Credentials", "1.0");
        registry.RequireCredentials = true;
        await context.MakeDueAsync("check");

        await context.RunJobsAsync();
        var refused = await context.AllocationAsync("check.refused", "1.0.0");
        var credentials = await context.AllocationAsync("check.credentials", "1.0.0");

        refused.Status.Should().Be("unknown", "the guard refuses the feed");
        credentials.Status.Should().Be("unknown", "the feed wants credentials");
        (await context.JobsAsync("check")).Should().BeEmpty();
    }

    [Test]
    [RequiresPostgres]
    public async Task Check_of_a_feed_that_is_down_all_along_ends_unknown()
    {
        await using var context = await FeedTestContext.StartAsync();
        await context.PutFeedsAsync("nuget/Check.Down", NuGetFeed(context.Registry.NuGetUrl));
        await context.NextAsync("nuget/Check.Down", "1.0");
        var (id, _, _, _) = await context.AllocationAsync("check.down", "1.0.0");
        context.Registry.FailAll = true;

        await context.MakeDueAsync("check");
        await context.RunJobsAsync();
        var first = await context.AllocationAsync("check.down", "1.0.0");
        var next = (await context.JobsAsync("check")).Single();
        await context.AgeAsync(id, TimeSpan.FromHours(25));
        await context.MakeDueAsync("check");
        await context.RunJobsAsync();
        var last = await context.AllocationAsync("check.down", "1.0.0");

        first.Status.Should().Be("allocated");
        first.CheckedAt.Should().BeNull("no feed could be read");
        next.RunAt.Should().Be(first.CreatedAt.AddMinutes(5), "a feed that is down doesn't make the check fail; it follows the timetable");
        last.Status.Should().Be("unknown");
    }

    [Test]
    [RequiresPostgres]
    public async Task Daily_sync_runs_once_a_day_across_instances()
    {
        await using var context = await FeedTestContext.StartAsync();
        var registry = context.Registry;
        registry.AddNpm("daily-tool", "1.0.0", "1.1.0");
        await context.PutFeedsAsync("semver/daily-tool", new JsonObject { ["type"] = "npm", ["url"] = registry.NpmUrl });
        var packageId = await context.ScalarAsync<long>("select id from packages where normalized_name = 'daily-tool'");
        var today = await context.ScalarAsync<DateOnly>("select (now() at time zone 'UTC')::date");
        var key = $"sync:{packageId}:{today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";

        await context.RunJobsAsync();
        var scheduled = await context.JobsAsync("sync");
        await context.MakeDueAsync("sync");
        await context.RunJobsAsync();
        var observations = await context.ScalarAsync<long>("select count(*) from observations where package_id = $1", packageId);
        var afterRun = await context.JobsAsync("sync");
        var second = await context.StartServerAsync();
        await context.RunJobsAsync(second);
        var afterSecond = await context.JobsAsync("sync");

        // The next day: the kept job is due at midnight and dropped without running.
        await context.ExecuteAsync("update jobs set key = $1, run_at = now() - interval '1 second' where kind = 'sync'", $"sync:{packageId}:{today.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        registry.AddNpm("daily-tool", "1.2.0");
        await context.RunJobsAsync(second);
        var nextDay = await context.JobsAsync("sync");
        var observationsNextDay = await context.ScalarAsync<long>("select count(*) from observations where package_id = $1", packageId);

        scheduled.Should().ContainSingle().Which.Key.Should().Be(key);
        observations.Should().Be(2, "the sync ran");
        afterRun.Should().ContainSingle("a sync that ran is kept until its day is over, so its key stays taken");
        afterRun[0].RunAt.Should().Be(today.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        afterSecond.Should().BeEquivalentTo(afterRun, "another instance doesn't schedule the day's sync again");
        nextDay.Should().BeEmpty();
        observationsNextDay.Should().Be(2, "the kept job didn't run again");
        FeedWorker.DailySyncDay(key).Should().Be(today);
        FeedWorker.DailySyncDay(null).Should().BeNull();
    }

    [Test]
    [RequiresPostgres]
    public async Task Daily_sync_that_fails_every_attempt_keeps_its_key_until_the_day_is_over()
    {
        await using var context = await FeedTestContext.StartAsync();
        var registry = context.Registry;
        registry.AddNpm("failing-daily", "1.0.0");
        await context.PutFeedsAsync("semver/failing-daily", new JsonObject { ["type"] = "npm", ["url"] = registry.NpmUrl });
        var packageId = await context.ScalarAsync<long>("select id from packages where normalized_name = 'failing-daily'");
        var today = await context.ScalarAsync<DateOnly>("select (now() at time zone 'UTC')::date");
        var key = $"sync:{packageId}:{today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        registry.FailAll = true;

        await context.RunJobsAsync();
        await context.ExecuteAsync("update jobs set attempts = $1 where key = $2", JobStore.MaxAttempts - 1, key);
        await context.MakeDueAsync("sync");
        await context.RunJobsAsync();
        var afterLastAttempt = await context.JobsAsync("sync");
        var lastError = await context.ScalarAsync<string>("select last_error from jobs where key = $1", key);
        var rescheduled = await context.Server.Services.GetRequiredService<JobStore>().ScheduleDailySyncsAsync(CancellationToken.None);

        // Midnight: the job is due, past its day, and dropped without reading the feed.
        registry.FailAll = false;
        await context.ExecuteAsync("update jobs set run_at = now() - interval '1 second', key = $1 where key = $2", $"sync:{packageId}:{today.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}", key);
        await context.RunJobsAsync();
        var nextDay = await context.JobsAsync("sync");
        var observations = await context.ScalarAsync<long>("select count(*) from observations where package_id = $1", packageId);

        afterLastAttempt.Should().ContainSingle("a daily sync isn't dropped after its last attempt, or its key would be free again");
        afterLastAttempt[0].Key.Should().Be(key);
        afterLastAttempt[0].RunAt.Should().Be(today.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), "it is kept until the next UTC midnight");
        afterLastAttempt[0].Attempts.Should().Be(JobStore.MaxAttempts);
        lastError.Should().NotBeNullOrEmpty("it keeps why it failed");
        rescheduled.Should().Be(0, "the day's key is still taken");
        nextDay.Should().BeEmpty("at midnight it is past its day and dropped");
        observations.Should().Be(0, "it didn't run again");
    }

    [Test]
    [RequiresPostgres]
    public async Task Job_that_reaches_its_deadline_has_failed_and_is_retried()
    {
        await using var context = await FeedTestContext.StartAsync();
        var registry = context.Registry;
        registry.AddNpm("slow-tool", "1.0.0");
        await context.PutFeedsAsync("semver/slow-tool", new JsonObject { ["type"] = "npm", ["url"] = registry.NpmUrl });
        var packageId = await context.ScalarAsync<long>("select id from packages where normalized_name = 'slow-tool'");
        var jobs = context.Server.Services.GetRequiredService<JobStore>();
        var worker = context.Server.Services.GetRequiredService<FeedWorker>();
        await jobs.EnqueueAsync(JobKind.Sync, packageId, null, null, null, CancellationToken.None);
        var claimed = (await jobs.ClaimAsync(1, FeedWorker.Lease, CancellationToken.None)).Single();
        registry.Delay = TimeSpan.FromSeconds(2);

        await worker.RunAsync(claimed, CancellationToken.None, TimeSpan.FromMilliseconds(300));
        registry.Delay = TimeSpan.Zero;
        var after = (await jobs.ListAsync(packageId, CancellationToken.None)).Single(x => x.Id == claimed.Id);
        var now = await context.ScalarAsync<DateTime>("select now()");

        after.Attempts.Should().Be(1);
        after.LastError.Should().NotBeNullOrEmpty();
        after.LockedUntil.Should().BeNull("the retry released the lease");
        after.RunAt.Should().BeAfter(now, "it is retried with backoff, not at once");
        FeedWorker.Lease.Subtract(FeedWorker.LeaseMargin).Should().Be(TimeSpan.FromSeconds(270), "a job is stopped 30 seconds before its lease runs out");
    }

    [Test]
    [RequiresPostgres]
    public async Task Enabled_worker_runs_due_jobs_by_itself()
    {
        await using var context = await FeedTestContext.StartAsync();
        await context.PutFeedsAsync("nuget/Hosted.Worker", NuGetFeed(context.Registry.NuGetUrl));
        await context.NextAsync("nuget/Hosted.Worker", "1.0");
        context.Registry.AddNuGet("Hosted.Worker", "1.0.0");
        await context.MakeDueAsync("check");

        await context.StartServerAsync("--Versioneer:Feeds:Worker:Enabled=true", "--Versioneer:Feeds:Worker:PollSeconds=1");
        var status = string.Empty;
        for (var waited = 0; waited < 100 && status != "seen"; waited++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            status = (await context.AllocationAsync("hosted.worker", "1.0.0")).Status;
        }

        status.Should().Be("seen");
    }

    [Test]
    public void Settings_have_defaults_and_bad_values_name_their_key()
    {
        var defaults = FeedWatcherSettings.From(Configuration());
        var set = FeedWatcherSettings.From(Configuration(
            ("Worker:Enabled", "false"),
            ("Worker:PollSeconds", "3"),
            ("DefaultExpectedFeeds", "false"),
            ("DefaultNuGetFeedUrl", "https://nuget.example.com/v3/index.json")));
        var badFlag = () => FeedWatcherSettings.From(Configuration(("Worker:Enabled", "sometimes")));
        var badPoll = () => FeedWatcherSettings.From(Configuration(("Worker:PollSeconds", "0")));
        var badUrl = () => FeedWatcherSettings.From(Configuration(("DefaultNuGetFeedUrl", "ftp://nuget.example.com/")));

        defaults.Should().Be(new FeedWatcherSettings(true, TimeSpan.FromSeconds(10), true, "https://api.nuget.org/v3/index.json"));
        set.Should().Be(new FeedWatcherSettings(false, TimeSpan.FromSeconds(3), false, "https://nuget.example.com/v3/index.json"));
        badFlag.Should().Throw<InvalidOperationException>().WithMessage("*Versioneer:Feeds:Worker:Enabled*");
        badPoll.Should().Throw<InvalidOperationException>().WithMessage("*Versioneer:Feeds:Worker:PollSeconds*");
        badUrl.Should().Throw<InvalidOperationException>().WithMessage("*Versioneer:Feeds:DefaultNuGetFeedUrl*");
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(x => new KeyValuePair<string, string?>($"{FeedSettings.Section}:{x.Key}", x.Value)))
            .Build();

    private static JsonObject NuGetFeed(string url) => new() { ["type"] = "nuget-v3", ["url"] = url };
}
