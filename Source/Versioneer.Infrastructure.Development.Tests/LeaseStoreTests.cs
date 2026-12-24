// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LeaseStoreTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Leases;
using Versioneer.Domain.Names;
using Versioneer.Infrastructure.Accounts;

/// <summary>
/// Package leases on each database (ADR 0022): the lease's row, the package lock, the package row the first lease
/// creates, and expiry with the database's clock.
/// </summary>
public abstract class LeaseStoreTests
{
    private const string CommitA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string CommitB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private readonly MigratedDatabaseFixture fixture;

    protected LeaseStoreTests(MigratedDatabaseFixture fixture)
    {
        this.fixture = fixture;
    }

    private DatabaseLeaseStore Store => new(this.fixture.Database);

    [Test]
    public async Task A_lease_round_trips_and_releasing_it_promotes_the_next()
    {
        var leases = new LeaseService(this.Store, EcosystemRegistry.Default);
        var first = await leases.TakeAsync(Take("Lease.RoundTrip", Holder(1), CommitA, 600), CancellationToken.None);
        var second = await leases.TakeAsync(Take("Lease.RoundTrip", Holder(2), CommitB, null), CancellationToken.None);
        var stored = await leases.PollAsync("nuget", "Lease.RoundTrip", first.Lease.Id, new LeaseHolder("admin", null, null, true), CancellationToken.None);

        await leases.ReleaseAsync("nuget", "lease.roundtrip", first.Lease.Id, Holder(1), CancellationToken.None);
        var ended = await leases.PollAsync("nuget", "Lease.RoundTrip", first.Lease.Id, Holder(1), CancellationToken.None);
        var promoted = await leases.PollAsync("nuget", "Lease.RoundTrip", second.Lease.Id, Holder(2), CancellationToken.None);

        first.Lease.Should().Match<LeaseRecord>(x => x.State == LeaseState.Held && x.HoldSeconds == 600 && x.Commit == CommitA && x.HolderRepository == "acme/tool"
            && x.HolderSubject == Holder(1).Subject && x.RunIdentity == Holder(1).RunIdentity && x.RunAttempt == "1" && x.Stage == "production");
        (first.Lease.HoldUntil - first.Lease.AcquiredAt).Should().Be(TimeSpan.FromSeconds(600));
        stored.Lease.Should().Be(first.Lease, "every column is read back as it was written; an admin's poll doesn't renew it");
        second.Position.Should().Be(1);
        second.Lease.Fence.Should().Be(first.Lease.Fence + 1);
        ended.Lease.Should().Match<LeaseRecord>(x => x.State == LeaseState.Ended && x.EndReason == LeaseEndReason.Released && x.EndedAt != null);
        promoted.Lease.State.Should().Be(LeaseState.Held);
        promoted.Position.Should().Be(0);
    }

    [Test]
    public async Task Concurrent_first_takes_create_the_package_once_and_line_up_behind_one_holder()
    {
        var leases = new LeaseService(this.Store, EcosystemRegistry.Default);

        var taken = await Task.WhenAll(Enumerable.Range(1, 8).Select(x => leases.TakeAsync(Take("Lease.Concurrent", Holder(x), null, null), CancellationToken.None)));

        taken.Count(x => x.Lease.State == LeaseState.Held).Should().Be(1);
        taken.Select(x => x.Lease.Fence).Should().BeEquivalentTo(Enumerable.Range(1, 8).Select(x => (long)x));
        taken.Where(x => x.Lease.State == LeaseState.Waiting).Select(x => x.Position).Should().BeEquivalentTo(Enumerable.Range(1, 7));
        taken.Select(x => x.Lease.PackageId).Distinct().Should().ContainSingle();
        (await this.CountPackagesAsync("lease.concurrent")).Should().Be(1);
        (await this.EventsAsync("nuget/Lease.Concurrent")).Should().ContainSingle()
            .Which.Should().Match<AuditEvent>(x => x.Action == "package.created" && x.Actor == Holder(1).Subject && x.Details == null);
    }

    [Test]
    public async Task The_first_lease_creates_the_package_under_the_callers_account_and_later_ones_keep_it()
    {
        var accounts = new AccountStore(this.fixture.Database, ProtectedNameList.Empty);
        var first = await accounts.CreateAccountAsync("lease-owner", "organization", "admin", CancellationToken.None);
        var other = await accounts.CreateAccountAsync("lease-other", "organization", "admin", CancellationToken.None);
        var leases = new LeaseService(this.Store, EcosystemRegistry.Default);

        var taken = await leases.TakeAsync(Take("Lease.Owned", Holder(1), null, null) with { AccountId = first.Id }, CancellationToken.None);
        var again = await leases.TakeAsync(Take("LEASE.owned", Holder(2), null, null) with { AccountId = other.Id }, CancellationToken.None);
        var row = await this.fixture.QueryAsync(
            "select ecosystem, name, normalized_name, account_id from packages where id = $1",
            x => (x.GetString(0), x.GetString(1), x.GetString(2), x.GetInt64(3)),
            taken.Lease.PackageId);

        again.Lease.PackageId.Should().Be(taken.Lease.PackageId);
        row.Should().Be(("nuget", "Lease.Owned", "lease.owned", first.Id));
        (await this.EventsAsync("nuget/Lease.Owned")).Should().ContainSingle().Which.Actor.Should().Be(Holder(1).Subject);
        (await this.EventsAsync("nuget/LEASE.owned")).Should().BeEmpty("the package existed");
    }

    [Test]
    public async Task A_take_that_is_not_committed_leaves_neither_the_package_nor_its_event()
    {
        await using (var session = await this.Store.BeginAsync(CancellationToken.None))
        {
            await session.LockPackageAsync(new PackageKey("nuget", "Lease.RolledBack", "lease.rolledback"), null, "test", CancellationToken.None);
        }

        (await this.CountPackagesAsync("lease.rolledback")).Should().Be(0);
        (await this.EventsAsync("nuget/Lease.RolledBack")).Should().BeEmpty();
    }

    [Test]
    public async Task A_held_lease_lapses_with_the_database_clock_and_the_next_take_holds_the_package()
    {
        var leases = new LeaseService(this.Store, EcosystemRegistry.Default, new LeaseSettings(TimeSpan.FromSeconds(1), TimeSpan.FromHours(1)));
        var first = await leases.TakeAsync(Take("Lease.Lapse", Holder(1), null, null), CancellationToken.None);

        await Task.Delay(TimeSpan.FromSeconds(1.5));
        var second = await leases.TakeAsync(Take("Lease.Lapse", Holder(2), null, null), CancellationToken.None);

        second.Lease.State.Should().Be(LeaseState.Held);
        second.Lease.Fence.Should().Be(first.Lease.Fence + 1);
        (await leases.PollAsync("nuget", "Lease.Lapse", first.Lease.Id, Holder(1), CancellationToken.None)).Lease.EndReason.Should().Be(LeaseEndReason.Expired);
    }

    [Test]
    public async Task The_schema_accepts_every_end_reason_the_server_writes_and_no_other()
    {
        // A reason the check refused would make expiry fail, so a lapsed lease would block its package.
        var leases = new LeaseService(this.Store, EcosystemRegistry.Default);
        var lease = (await leases.TakeAsync(Take("Lease.EndReasons", Holder(1), null, null), CancellationToken.None)).Lease;
        await leases.ReleaseAsync("nuget", "Lease.EndReasons", lease.Id, Holder(1), CancellationToken.None);

        foreach (var reason in Enum.GetValues<LeaseEndReason>())
        {
            await this.SetEndReasonAsync(lease.Id, reason.ToString().ToLowerInvariant());
            (await leases.PollAsync("nuget", "Lease.EndReasons", lease.Id, Holder(1), CancellationToken.None)).Lease.EndReason.Should().Be(reason);
        }

        var unknown = () => this.SetEndReasonAsync(lease.Id, "finished");
        await unknown.Should().ThrowAsync<DbException>().WithMessage("*leases_end_reason*");
    }

    [Test]
    public async Task The_schema_allows_one_held_lease_and_only_full_commit_names()
    {
        var leases = new LeaseService(this.Store, EcosystemRegistry.Default);
        await leases.TakeAsync(Take("Lease.Schema", Holder(1), CommitA, null), CancellationToken.None);
        var second = (await leases.TakeAsync(Take("Lease.Schema", Holder(2), null, null), CancellationToken.None)).Lease;

        var held = () => this.fixture.ExecuteAsync("update leases set state = 'held', acquired_at = queued_at, hold_until = queued_at where id = $1", second.Id);
        var shortCommit = () => this.fixture.ExecuteAsync("update leases set commit_sha = 'abc' where id = $1", second.Id);
        var upperCase = () => this.fixture.ExecuteAsync("update leases set commit_sha = $1 where id = $2", CommitA.ToUpperInvariant(), second.Id);

        await held.Should().ThrowAsync<DbException>().WithMessage("*leases_held*");
        await shortCommit.Should().ThrowAsync<DbException>().WithMessage("*leases_commit_sha*");
        await upperCase.Should().ThrowAsync<DbException>().WithMessage("*leases_commit_sha*");
        (await this.fixture.ExecuteAsync("update leases set commit_sha = $1 where id = $2", new string('0', 64), second.Id)).Should().Be(1);
    }

    [Test]
    public async Task A_new_lease_deletes_the_packages_ended_ones_after_90_days_but_the_line_goes_on()
    {
        var leases = new LeaseService(this.Store, EcosystemRegistry.Default);
        var ended = new List<LeaseRecord>();
        for (var run = 1; run <= 4; run++)
        {
            var lease = (await leases.TakeAsync(Take("Lease.Old", Holder(run), null, null), CancellationToken.None)).Lease;
            await leases.ReleaseAsync("nuget", "Lease.Old", lease.Id, Holder(run), CancellationToken.None);
            ended.Add(lease);
        }

        var other = (await leases.TakeAsync(Take("Lease.OldToo", Holder(1), null, null), CancellationToken.None)).Lease;
        await leases.ReleaseAsync("nuget", "Lease.OldToo", other.Id, Holder(1), CancellationToken.None);
        await this.EndedDaysAgoAsync(ended[0], 91);
        await this.EndedDaysAgoAsync(ended[1], 89);
        await this.EndedDaysAgoAsync(ended[3], 400);
        await this.EndedDaysAgoAsync(other, 400);

        await using (var session = await this.Store.BeginAsync(CancellationToken.None))
        {
            await session.DeleteEndedLeasesAsync(ended[0].PackageId, DateTime.UtcNow.AddDays(-90), CancellationToken.None);
            await session.CommitAsync(CancellationToken.None);
        }

        (await this.FencesAsync(ended[0].PackageId)).Should().Be("2 3 4", "the newest one gives the next number, however old it is");
        var next = (await leases.TakeAsync(Take("Lease.Old", Holder(5), null, null), CancellationToken.None)).Lease;
        next.Fence.Should().Be(5);
        (await this.FencesAsync(next.PackageId)).Should().Be("2 3 4 5", "the lease before it goes with the next one");
        (await this.FencesAsync(other.PackageId)).Should().Be("1", "it is another package's");
    }

    [Test]
    public async Task Many_builds_of_many_packages_take_poll_and_release_without_an_error()
    {
        var leases = new LeaseService(this.Store, EcosystemRegistry.Default);

        var fences = await Task.WhenAll(Enumerable.Range(0, 60).Select(async x =>
        {
            var name = $"Lease.Busy{x % 6}";
            var taken = (await leases.TakeAsync(Take(name, Holder(x), null, null), CancellationToken.None)).Lease;
            await leases.PollAsync("nuget", name, taken.Id, Holder(x), CancellationToken.None);
            await leases.ReleaseAsync("nuget", name, taken.Id, Holder(x), CancellationToken.None);
            return (name, taken.Fence);
        }));

        foreach (var package in fences.GroupBy(x => x.name))
        {
            package.Select(x => x.Fence).Should().BeEquivalentTo(Enumerable.Range(1, 10).Select(x => (long)x));
        }
    }

    private static LeaseHolder Holder(int run) => new("oidc:github:acme/tool", "acme/tool", $"oidc:github:acme/tool/{run}");

    private static TakeLeaseRequest Take(string name, LeaseHolder holder, string? commit, int? holdSeconds) =>
        new("nuget", name, holder, "production", commit, "1", holdSeconds, null);

    private Task<IReadOnlyList<AuditEvent>> EventsAsync(string target) => new AuditLog(this.fixture.Database).ListAsync(target, 100, CancellationToken.None);

    private async Task SetEndReasonAsync(Guid lease, string reason) =>
        (await this.fixture.ExecuteAsync("update leases set end_reason = $1 where id = $2", reason, lease)).Should().Be(1);

    private Task<int> EndedDaysAgoAsync(LeaseRecord lease, int days) =>
        this.fixture.ExecuteAsync("update leases set ended_at = $1 where id = $2", DateTime.UtcNow.AddDays(-days), lease.Id);

    private Task<string> FencesAsync(long packageId) =>
        this.fixture.QueryAsync("select string_agg(cast(fence as varchar(20)), ' ') from (select fence from leases where package_id = $1) x", x => string.Join(' ', x.GetString(0).Split(' ').Order(StringComparer.Ordinal)), packageId);

    private Task<long> CountPackagesAsync(string normalizedName) =>
        this.fixture.QueryAsync("select cast(count(*) as bigint) from packages where ecosystem = 'nuget' and normalized_name = $1", x => x.GetInt64(0), normalizedName);
}
