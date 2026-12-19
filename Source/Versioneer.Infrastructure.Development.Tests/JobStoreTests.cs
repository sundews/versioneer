// --------------------------------------------------------------------------------------------------------------------
// <copyright file="JobStoreTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Npgsql;
using TUnit.Core;
using Versioneer.Development.Testing;
using Versioneer.Domain.Allocation;
using Versioneer.Infrastructure.Feeds;
using Versioneer.Infrastructure.Packages;

/// <summary>
/// The job queue against PostgreSQL (ADR 0017). Claiming takes any due job, so each test has its own database.
/// </summary>
public sealed class JobStoreTests
{
    private const string Actor = "test";

    [Test]
    [RequiresPostgres]
    public async Task Two_instances_claiming_at_once_never_get_the_same_job()
    {
        const int count = 60;
        await using var database = await ScratchDatabase.CreateMigratedAsync();
        await using var instanceA = database.CreateDataSource();
        await using var instanceB = database.CreateDataSource();
        var packageId = await CreatePackageAsync(instanceA, "Jobs.Claim");
        var queueA = new JobStore(instanceA);
        var queueB = new JobStore(instanceB);
        for (var i = 0; i < count; i++)
        {
            await queueA.EnqueueAsync(JobKind.Sync, packageId, null, null, null, CancellationToken.None);
        }

        var claimed = new ConcurrentBag<Job>();
        await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(async () =>
        {
            var queue = i % 2 == 0 ? queueA : queueB;
            while (await queue.ClaimAsync(3, TimeSpan.FromMinutes(5), CancellationToken.None) is { Count: > 0 } jobs)
            {
                foreach (var job in jobs)
                {
                    claimed.Add(job);
                }
            }
        })));
        var afterwards = await queueA.ClaimAsync(10, TimeSpan.FromMinutes(5), CancellationToken.None);

        claimed.Select(x => x.Id).Should().OnlyHaveUniqueItems();
        claimed.Should().HaveCount(count);
        claimed.Should().OnlyContain(x => x.Attempts == 1 && x.LockedUntil > x.RunAt);
        afterwards.Should().BeEmpty("every job is leased");
    }

    [Test]
    [RequiresPostgres]
    public async Task Jobs_are_claimed_when_due_and_rescheduled_retried_or_completed()
    {
        await using var database = await ScratchDatabase.CreateMigratedAsync();
        await using var dataSource = database.CreateDataSource();
        var packageId = await CreatePackageAsync(dataSource, "Jobs.Lifecycle");
        var queue = new JobStore(dataSource);
        var now = await UtcNowAsync(dataSource);

        var due = await queue.EnqueueAsync(JobKind.Sync, packageId, null, null, null, CancellationToken.None);
        var later = await queue.EnqueueAsync(JobKind.Sync, packageId, null, null, now.AddHours(1), CancellationToken.None);
        var first = await queue.ClaimAsync(10, TimeSpan.FromMinutes(5), CancellationToken.None);
        await queue.RescheduleAsync(first[0], now.AddMinutes(-1), "feed down", CancellationToken.None);
        var retried = await queue.ClaimAsync(10, TimeSpan.FromMinutes(5), CancellationToken.None);
        await queue.RescheduleAsync(retried[0], now.AddMinutes(-1), null, CancellationToken.None);
        var planned = await queue.ClaimAsync(10, TimeSpan.FromMinutes(5), CancellationToken.None);
        await queue.RetryAsync(planned[0], JobStore.RetryDelay(planned[0].Attempts), "still down", CancellationToken.None);
        var waiting = await queue.ClaimAsync(10, TimeSpan.FromMinutes(5), CancellationToken.None);
        var listed = await queue.ListAsync(packageId, CancellationToken.None);
        var completed = await queue.CompleteAsync(listed.Single(x => x.Id == due!.Value), CancellationToken.None);
        var dropped = await queue.DropAsync(listed.Single(x => x.Id == later!.Value), CancellationToken.None);
        var empty = await queue.ListAsync(packageId, CancellationToken.None);

        first.Select(x => x.Id).Should().Equal(due!.Value);
        completed.Should().BeTrue("an unclaimed job has no lease to lose");
        dropped.Should().BeTrue();
        first[0].LockedUntil.Should().BeCloseTo(first[0].RunAt.AddMinutes(5), TimeSpan.FromMinutes(1));
        retried.Single().Attempts.Should().Be(2, "a retry keeps its attempts");
        retried.Single().LastError.Should().Be("feed down");
        planned.Single().Attempts.Should().Be(1, "a planned next run starts its attempts again");
        planned.Single().LastError.Should().BeNull();
        waiting.Should().BeEmpty("the retry is due in a minute and the other job in an hour");
        listed.Single(x => x.Id == due.Value).LastError.Should().Be("still down");
        listed.Single(x => x.Id == due.Value).LockedUntil.Should().BeNull();
        empty.Should().BeEmpty();
    }

    [Test]
    [RequiresPostgres]
    public async Task A_job_whose_lease_ran_out_is_claimed_again()
    {
        await using var database = await ScratchDatabase.CreateMigratedAsync();
        await using var dataSource = database.CreateDataSource();
        var packageId = await CreatePackageAsync(dataSource, "Jobs.Lease");
        var queue = new JobStore(dataSource);
        await queue.EnqueueAsync(JobKind.Sync, packageId, null, null, null, CancellationToken.None);

        var first = await queue.ClaimAsync(1, TimeSpan.FromMilliseconds(1), CancellationToken.None);
        await Task.Delay(50);
        var second = await queue.ClaimAsync(1, TimeSpan.FromMinutes(5), CancellationToken.None);
        var third = await queue.ClaimAsync(1, TimeSpan.FromMinutes(5), CancellationToken.None);

        second.Single().Id.Should().Be(first.Single().Id);
        second.Single().Attempts.Should().Be(2);
        third.Should().BeEmpty();
    }

    [Test]
    [RequiresPostgres]
    public async Task Finishing_writes_of_an_instance_whose_lease_ran_out_change_nothing()
    {
        await using var database = await ScratchDatabase.CreateMigratedAsync();
        await using var dataSource = database.CreateDataSource();
        var packageId = await CreatePackageAsync(dataSource, "Jobs.Fence");
        var queue = new JobStore(dataSource);
        await queue.EnqueueAsync(JobKind.Sync, packageId, null, null, null, CancellationToken.None);

        // Instance A's lease runs out while it still works on the job; instance B claims it again.
        var stale = (await queue.ClaimAsync(1, TimeSpan.FromMilliseconds(1), CancellationToken.None)).Single();
        await Task.Delay(50);
        var current = (await queue.ClaimAsync(1, TimeSpan.FromMinutes(5), CancellationToken.None)).Single();
        var staleWrites = new[]
        {
            await queue.RetryAsync(stale, TimeSpan.FromHours(1), "A failed", CancellationToken.None),
            await queue.RescheduleAsync(stale, DateTime.UtcNow.AddHours(2), null, CancellationToken.None),
            await queue.CompleteAsync(stale, CancellationToken.None),
            await queue.DropAsync(stale, CancellationToken.None),
        };
        var afterStale = (await queue.ListAsync(packageId, CancellationToken.None)).Single();
        var retried = await queue.RetryAsync(current, TimeSpan.FromMinutes(1), "B failed", CancellationToken.None);
        var afterRetry = (await queue.ListAsync(packageId, CancellationToken.None)).Single();
        var completedAfterRelease = await queue.CompleteAsync(current, CancellationToken.None);

        current.Id.Should().Be(stale.Id);
        current.LockedUntil.Should().BeAfter(stale.LockedUntil!.Value);
        staleWrites.Should().AllBeEquivalentTo(false, "A no longer holds the lease");
        afterStale.LockedUntil.Should().Be(current.LockedUntil, "B's lease is untouched");
        afterStale.LastError.Should().BeNull();
        afterStale.Attempts.Should().Be(2);
        retried.Should().BeTrue("B holds the lease");
        afterRetry.LastError.Should().Be("B failed");
        afterRetry.LockedUntil.Should().BeNull();
        completedAfterRelease.Should().BeFalse("B released the lease with its retry");
    }

    [Test]
    [RequiresPostgres]
    public async Task Jobs_are_found_and_deleted_by_key()
    {
        await using var database = await ScratchDatabase.CreateMigratedAsync();
        await using var dataSource = database.CreateDataSource();
        var packageId = await CreatePackageAsync(dataSource, "Jobs.Key");
        var queue = new JobStore(dataSource);
        var key = JobStore.ImportKey(packageId);
        var id = await queue.EnqueueAsync(JobKind.Sync, packageId, null, key, null, CancellationToken.None);
        var claimed = (await queue.ClaimAsync(1, TimeSpan.FromMinutes(5), CancellationToken.None)).Single();

        var found = await queue.FindByKeyAsync(key, CancellationToken.None);
        var deleted = await queue.DeleteByKeyAsync(key, CancellationToken.None);
        var again = await queue.DeleteByKeyAsync(key, CancellationToken.None);
        var gone = await queue.FindByKeyAsync(key, CancellationToken.None);
        var completed = await queue.CompleteAsync(claimed, CancellationToken.None);

        key.Should().Be($"import:{packageId}");
        found!.Id.Should().Be(id!.Value);
        deleted.Should().BeTrue("a job is deleted by its key whoever holds its lease");
        again.Should().BeFalse();
        gone.Should().BeNull();
        completed.Should().BeFalse("the instance that held it finds it gone");
    }

    [Test]
    [RequiresPostgres]
    public async Task Daily_syncs_are_scheduled_once_per_package_with_expected_feeds_and_day()
    {
        await using var database = await ScratchDatabase.CreateMigratedAsync();
        await using var dataSource = database.CreateDataSource();
        var withFeeds = await CreatePackageAsync(dataSource, "Jobs.Sync.A");
        var alsoWithFeeds = await CreatePackageAsync(dataSource, "Jobs.Sync.B");
        var withoutFeeds = await CreatePackageAsync(dataSource, "Jobs.Sync.C");
        var feeds = new FeedStore(dataSource);
        await feeds.SetExpectedAsync(Key("Jobs.Sync.A"), [ExpectedFeed.NuGetOrg], Actor, CancellationToken.None);
        await feeds.SetExpectedAsync(Key("Jobs.Sync.B"), [ExpectedFeed.NuGetOrg], Actor, CancellationToken.None);
        var queue = new JobStore(dataSource);
        var today = DateOnly.FromDateTime(await UtcNowAsync(dataSource));

        var first = await queue.ScheduleDailySyncsAsync(CancellationToken.None);
        var second = await queue.ScheduleDailySyncsAsync(CancellationToken.None);
        var byKey = await queue.EnqueueAsync(JobKind.Sync, withFeeds, null, JobStore.DailySyncKey(withFeeds, today), null, CancellationToken.None);
        var jobs = (await queue.ListAsync(withFeeds, CancellationToken.None)).Concat(await queue.ListAsync(alsoWithFeeds, CancellationToken.None)).ToList();

        first.Should().Be(2);
        second.Should().Be(0, "the key is unique per package and day, whichever instance schedules it");
        byKey.Should().BeNull();
        (await queue.ListAsync(withoutFeeds, CancellationToken.None)).Should().BeEmpty();
        jobs.Select(x => x.Key).Should().BeEquivalentTo([$"sync:{withFeeds}:{today:yyyy-MM-dd}", $"sync:{alsoWithFeeds}:{today:yyyy-MM-dd}"]);
        jobs.Should().OnlyContain(x => x.Kind == JobKind.Sync && x.AllocationId == null && DateOnly.FromDateTime(x.RunAt) == today);
        jobs.Select(x => x.RunAt).Distinct().Should().HaveCount(2, "the syncs are spread over the day by package");
    }

    [Test]
    public void Retries_back_off_by_the_square_of_the_attempts_up_to_an_hour()
    {
        JobStore.RetryDelay(1).Should().Be(TimeSpan.FromMinutes(1));
        JobStore.RetryDelay(3).Should().Be(TimeSpan.FromMinutes(9));
        JobStore.RetryDelay(7).Should().Be(TimeSpan.FromMinutes(49));
        JobStore.RetryDelay(8).Should().Be(TimeSpan.FromHours(1));
        JobStore.RetryDelay(1000).Should().Be(TimeSpan.FromHours(1));
    }

    [Test]
    public async Task Kinds_other_than_check_and_sync_are_refused()
    {
        var queue = new JobStore(null!);

        var enqueue = () => queue.EnqueueAsync("cleanup", 1, null, null, null, CancellationToken.None);

        await enqueue.Should().ThrowAsync<ArgumentException>();
    }

    private static PackageKey Key(string name) => new("nuget", name, name.ToLowerInvariant());

    private static async Task<long> CreatePackageAsync(NpgsqlDataSource dataSource, string name) =>
        (await new PackageStore(dataSource).CreateAsync(Key(name), null, null, false, Actor, CancellationToken.None)).Id;

    private static async Task<DateTime> UtcNowAsync(NpgsqlDataSource dataSource)
    {
        await using var command = dataSource.CreateCommand("select now()");
        return DateTime.SpecifyKind((DateTime)(await command.ExecuteScalarAsync())!, DateTimeKind.Utc);
    }
}
