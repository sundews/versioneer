// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LeaseStoreTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Development.Testing;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Leases;
using Versioneer.Domain.Versioning;
using Versioneer.Infrastructure.Packages;

/// <summary>Package leases against PostgreSQL (ADR 0022): migration 0009, the package lock, expiry with the database's clock.</summary>
[ClassDataSource<MigratedDatabaseFixture>(Shared = SharedType.PerClass)]
public sealed class LeaseStoreTests
{
    private const string CommitA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string CommitB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private readonly MigratedDatabaseFixture fixture;

    public LeaseStoreTests(MigratedDatabaseFixture fixture)
    {
        this.fixture = fixture;
    }

    private PostgresVersionStore Store => new(this.fixture.DataSource);

    [Test]
    [RequiresPostgres]
    public async Task A_lease_round_trips_and_allocating_with_it_records_the_allocation_and_promotes_the_next()
    {
        var leases = new LeaseService(this.Store, EcosystemRegistry.Default);
        var versions = new NextVersionService(this.Store, EcosystemRegistry.Default);
        var first = await leases.TakeAsync(Take("Lease.RoundTrip", Holder(1), CommitA, 600), CancellationToken.None);
        var second = await leases.TakeAsync(Take("Lease.RoundTrip", Holder(2), CommitB, null), CancellationToken.None);
        var set = await leases.SetBaseAsync("nuget", "Lease.RoundTrip", first.Lease.Id, Holder(1), null, null, CancellationToken.None);

        var result = await versions.NextAsync(
            new NextVersionRequest("nuget", "Lease.RoundTrip", "three-part", "1.0", Bump.None, "production", true, RunIdentity: Holder(1).RunIdentity, Actor: Holder(1).Subject, Commit: CommitA, LeaseId: first.Lease.Id),
            CancellationToken.None);
        var ended = await leases.PollAsync("nuget", "Lease.RoundTrip", first.Lease.Id, Holder(1), CancellationToken.None);
        var promoted = await leases.PollAsync("nuget", "Lease.RoundTrip", second.Lease.Id, Holder(2), CancellationToken.None);

        first.Lease.Should().Match<LeaseRecord>(x => x.State == LeaseState.Held && x.HoldSeconds == 600 && x.Commit == CommitA && x.HolderRepository == "acme/tool" && x.Stage == "production");
        (first.Lease.HoldUntil - first.Lease.AcquiredAt).Should().Be(TimeSpan.FromSeconds(600));
        second.Position.Should().Be(1);
        second.Lease.Fence.Should().Be(first.Lease.Fence + 1);
        set.Lease.BaseSet.Should().BeTrue();
        set.Lease.BaseVersion.Should().BeNull();
        result.Version.Should().Be("1.0.0");
        ended.Lease.Should().Match<LeaseRecord>(x => x.State == LeaseState.Ended && x.EndReason == LeaseEndReason.Allocated && x.AllocationId != null && x.EndedAt != null);
        promoted.Lease.State.Should().Be(LeaseState.Held);
        promoted.Position.Should().Be(0);
    }

    [Test]
    [RequiresPostgres]
    public async Task Concurrent_takes_line_up_behind_one_holder()
    {
        var leases = new LeaseService(this.Store, EcosystemRegistry.Default);

        var taken = await Task.WhenAll(Enumerable.Range(1, 8).Select(x => leases.TakeAsync(Take("Lease.Concurrent", Holder(x), null, null), CancellationToken.None)));

        taken.Count(x => x.Lease.State == LeaseState.Held).Should().Be(1);
        taken.Select(x => x.Lease.Fence).Should().OnlyHaveUniqueItems();
        taken.Where(x => x.Lease.State == LeaseState.Waiting).Select(x => x.Position).Should().BeEquivalentTo(Enumerable.Range(1, 7));
    }

    [Test]
    [RequiresPostgres]
    public async Task A_held_lease_lapses_with_the_database_clock_and_a_lease_less_stable_version_waits_for_it()
    {
        var leases = new LeaseService(this.Store, EcosystemRegistry.Default, new LeaseSettings(TimeSpan.FromSeconds(1), TimeSpan.FromHours(1)));
        var versions = new NextVersionService(this.Store, EcosystemRegistry.Default, new LeaseSettings(TimeSpan.FromSeconds(1), TimeSpan.FromHours(1)));
        var first = await leases.TakeAsync(Take("Lease.Lapse", Holder(1), null, null), CancellationToken.None);
        var stable = new NextVersionRequest("nuget", "Lease.Lapse", "three-part", "1.0", Bump.None, "production", true, RunIdentity: Holder(2).RunIdentity, Actor: Holder(2).Subject);

        var held = () => versions.NextAsync(stable, CancellationToken.None);
        (await held.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.LeaseHeld);
        await Task.Delay(TimeSpan.FromSeconds(1.5));

        (await versions.NextAsync(stable, CancellationToken.None)).Version.Should().Be("1.0.0");
        (await leases.PollAsync("nuget", "Lease.Lapse", first.Lease.Id, Holder(1), CancellationToken.None)).Lease.EndReason.Should().Be(LeaseEndReason.Expired);
    }

    [Test]
    [RequiresPostgres]
    public async Task A_hotfix_lease_round_trips_its_flag_and_the_patch_step_counts_under_the_package_lock()
    {
        var leases = new LeaseService(this.Store, EcosystemRegistry.Default);
        var versions = new NextVersionService(this.Store, EcosystemRegistry.Default);
        var initial = await AllocateAsync(leases, versions, "Lease.Hotfix", 1, null, false, CommitA);
        var refused = async () => await AllocateAsync(leases, versions, "Lease.Hotfix", 2, initial, true, CommitB);
        (await refused.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.HotfixNotAllowed, "step 1 leaves no room");
        await new PackageStore(this.fixture.DataSource).UpdateAsync(new PackageKey("nuget", "Lease.Hotfix", "lease.hotfix"), new PackageUpdate(PatchStep: 10), "test", CancellationToken.None);

        var ordinary = await AllocateAsync(leases, versions, "Lease.Hotfix", 3, initial, false, CommitA);
        var taken = await leases.TakeAsync(Take("Lease.Hotfix", Holder(4), CommitB, null), CancellationToken.None);
        var based = await leases.SetBaseAsync("nuget", "Lease.Hotfix", taken.Lease.Id, Holder(4), initial, CommitA, true, CancellationToken.None);
        var polled = await leases.PollAsync("nuget", "Lease.Hotfix", taken.Lease.Id, Holder(4), CancellationToken.None);
        var hotfix = await versions.NextAsync(Request("Lease.Hotfix", 4, CommitB, taken.Lease.Id), CancellationToken.None);
        var second = async () => await AllocateAsync(leases, versions, "Lease.Hotfix", 5, initial, true, CommitB);
        var secondError = (await second.Should().ThrowAsync<VersioningException>()).Which;
        var next = await AllocateAsync(leases, versions, "Lease.Hotfix", 6, ordinary, false, CommitA);

        initial.Should().Be("1.3.0");
        ordinary.Should().Be("1.3.10");
        taken.PatchStep.Should().Be(10);
        based.Lease.Should().Match<LeaseRecord>(x => x.Hotfix && x.BaseVersion == "1.3.0" && x.BaseCommit == CommitA);
        polled.Lease.Hotfix.Should().BeTrue("the flag is stored on the lease row");
        hotfix.Should().Match<NextVersionResult>(x => x.Version == "1.3.1" && x.Hotfix && x.Line == "1.3");
        secondError.Error.Should().Be(VersioningError.HotfixRoomTaken);
        secondError.Message.Should().Contain("1.3.1");
        next.Should().Be("1.3.20", "the hotfix of 1.3.0 is below the base 1.3.10, and the next ordinary patch is the boundary after it");
    }

    private static LeaseHolder Holder(int run) => new("oidc:github:acme/tool", "acme/tool", $"oidc:github:acme/tool/{run}");

    private static NextVersionRequest Request(string name, int run, string commit, Guid leaseId) =>
        new("nuget", name, "three-part", "1.3", Bump.None, "production", true, RunIdentity: Holder(run).RunIdentity, Actor: Holder(run).Subject, Commit: commit, LeaseId: leaseId);

    /// <summary>Takes a lease, sets its base and allocates with it; a refusal releases the lease.</summary>
    private static async Task<string> AllocateAsync(LeaseService leases, NextVersionService versions, string name, int run, string? baseVersion, bool hotfix, string commit)
    {
        var lease = await leases.TakeAsync(Take(name, Holder(run), commit, null), CancellationToken.None);
        try
        {
            await leases.SetBaseAsync("nuget", name, lease.Lease.Id, Holder(run), baseVersion, null, hotfix, CancellationToken.None);
            return (await versions.NextAsync(Request(name, run, commit, lease.Lease.Id), CancellationToken.None)).Version;
        }
        catch
        {
            await leases.ReleaseAsync("nuget", name, lease.Lease.Id, Holder(run), CancellationToken.None);
            throw;
        }
    }

    private static TakeLeaseRequest Take(string name, LeaseHolder holder, string? commit, int? holdSeconds) =>
        new("nuget", name, holder, "production", commit, "1", holdSeconds, null);
}
