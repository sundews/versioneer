// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LeaseTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Development.Tests;

using System;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Development.Testing;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Leases;
using Versioneer.Domain.Versioning;

/// <summary>
/// The package lease (ADR 0022): the waiting line, expiry, renewal and release, who may use a lease, and its commit.
/// </summary>
public sealed class LeaseTests : IDisposable
{
    private const string CommitA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly DateTime Start = new(2026, 12, 15, 10, 20, 30, DateTimeKind.Utc);
    private static readonly LeaseHolder First = new("oidc:github:acme/tool", "acme/tool", "oidc:github:acme/tool/1");
    private static readonly LeaseHolder Second = new("oidc:github:acme/tool", "acme/tool", "oidc:github:acme/tool/2");
    private static readonly LeaseHolder Third = new("oidc:github:acme/tool", "acme/tool", "oidc:github:acme/tool/3");
    private readonly InMemoryLeaseStore store = new() { UtcNow = Start };
    private readonly LeaseService leases;

    public LeaseTests()
    {
        this.leases = new LeaseService(this.store, EcosystemRegistry.Default);
    }

    private static PackageKey Key => new("nuget", "Test.Package", "test.package");

    public void Dispose() => this.store.Dispose();

    [Test]
    public async Task Leases_are_held_first_come_first_served_and_released_to_the_next_in_line()
    {
        var first = await this.TakeAsync(First);
        var second = await this.TakeAsync(Second);
        var third = await this.TakeAsync(Third);

        first.Lease.State.Should().Be(LeaseState.Held);
        first.Position.Should().Be(0);
        second.Lease.State.Should().Be(LeaseState.Waiting);
        second.Position.Should().Be(1);
        third.Position.Should().Be(2);
        first.Lease.Fence.Should().BeLessThan(second.Lease.Fence);
        second.Lease.Fence.Should().BeLessThan(third.Lease.Fence);

        await this.ReleaseAsync(first, First);

        var promoted = await this.PollAsync(second, Second);
        var waiting = await this.PollAsync(third, Third);
        promoted.Lease.State.Should().Be(LeaseState.Held);
        promoted.Lease.AcquiredAt.Should().Be(Start);
        promoted.Lease.HoldUntil.Should().Be(Start + LeaseSettings.DefaultHold);
        waiting.Position.Should().Be(1);
        (await this.PollAsync(first, First)).Lease.EndReason.Should().Be(LeaseEndReason.Released);
    }

    [Test]
    public async Task A_held_lease_lapses_without_renewal_and_the_next_in_line_holds_it()
    {
        var first = await this.TakeAsync(First);
        var second = await this.TakeAsync(Second);

        this.store.UtcNow = Start.AddSeconds(100);
        await this.PollAsync(second, Second);
        this.store.UtcNow = Start.AddSeconds(121);
        var promoted = await this.PollAsync(second, Second);

        promoted.Lease.State.Should().Be(LeaseState.Held);
        var lapsed = await this.PollAsync(first, First);
        lapsed.Lease.State.Should().Be(LeaseState.Ended);
        lapsed.Lease.EndReason.Should().Be(LeaseEndReason.Expired);
        var renew = () => this.leases.RenewAsync("nuget", "Test.Package", first.Lease.Id, First, CancellationToken.None);
        (await renew.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.LeaseEnded);
    }

    [Test]
    public async Task Renewal_keeps_a_lease_until_its_hold_time_and_a_silent_waiter_is_dropped()
    {
        var first = await this.TakeAsync(First, holdSeconds: 300);
        var second = await this.TakeAsync(Second);

        for (var seconds = 60; seconds <= 240; seconds += 60)
        {
            this.store.UtcNow = Start.AddSeconds(seconds);
            var renewed = await this.leases.RenewAsync("nuget", "Test.Package", first.Lease.Id, First, CancellationToken.None);
            renewed.Lease.ExpiresAt.Should().Be(this.store.UtcNow.AddSeconds(120));
        }

        (await this.PollAsync(second, Second)).Lease.EndReason.Should().Be(LeaseEndReason.Dropped, "it wasn't polled for longer than the expiry");
        var third = await this.TakeAsync(Third);
        third.Position.Should().Be(1, "the dropped waiter left the line");

        this.store.UtcNow = Start.AddSeconds(301);
        var abandoned = await this.PollAsync(first, First);
        abandoned.Lease.EndReason.Should().Be(LeaseEndReason.Abandoned, "the hold time passed, renewals or not");
        (await this.PollAsync(third, Third)).Lease.State.Should().Be(LeaseState.Held);
    }

    [Test]
    public async Task The_hold_time_is_capped_by_the_server_and_the_same_run_gets_its_lease_back()
    {
        var first = await this.TakeAsync(First, holdSeconds: 999_999);
        var again = await this.TakeAsync(First);

        first.Lease.HoldUntil.Should().Be(Start + LeaseSettings.Default.MaxHold);
        again.Lease.Id.Should().Be(first.Lease.Id);
        this.store.GetLeases(Key).Should().HaveCount(1);
    }

    [Test]
    public async Task Releasing_is_idempotent_and_only_the_owner_or_an_admin_may_use_a_lease()
    {
        var first = await this.TakeAsync(First);
        var foreign = new LeaseHolder("oidc:github:evil/tool", "evil/tool", "oidc:github:evil/tool/9");

        var poll = () => this.PollAsync(first, foreign);
        var release = () => this.ReleaseAsync(first, foreign);
        (await poll.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.LeaseOwnedByAnotherRun);
        (await release.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.LeaseOwnedByAnotherRun);

        await this.ReleaseAsync(first, First);
        await this.ReleaseAsync(first, First);
        await this.leases.ReleaseAsync("nuget", "Test.Package", Guid.NewGuid(), First, CancellationToken.None);
        await this.leases.ReleaseAsync("nuget", "Unknown.Package", Guid.NewGuid(), First, CancellationToken.None);
        (await this.PollAsync(first, new LeaseHolder("admin", null, null, true))).Lease.EndReason.Should().Be(LeaseEndReason.Released);
        var unknown = () => this.leases.PollAsync("nuget", "Test.Package", Guid.NewGuid(), First, CancellationToken.None);
        (await unknown.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.LeaseNotFound);
    }

    [Test]
    public async Task The_commit_of_a_lease_is_stored_in_lower_case()
    {
        var taken = await this.leases.TakeAsync(Take(First, CommitA.ToUpperInvariant()), CancellationToken.None);

        taken.Lease.Commit.Should().Be(CommitA);
        this.store.GetLeases(Key).Should().ContainSingle().Which.Commit.Should().Be(CommitA);
    }

    [Test]
    [Arguments("abc123")]
    [Arguments("gggggggggggggggggggggggggggggggggggggggg")]
    [Arguments("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task Abbreviated_or_malformed_commits_are_rejected(string commit)
    {
        var take = () => this.leases.TakeAsync(Take(First, commit), CancellationToken.None);

        (await take.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.InvalidRequest);
        this.store.GetLeases(Key).Should().BeEmpty();
    }

    private static TakeLeaseRequest Take(LeaseHolder holder, string? commit = null, int? holdSeconds = null) =>
        new("nuget", "Test.Package", holder, "production", commit, null, holdSeconds, null);

    private Task<LeaseView> TakeAsync(LeaseHolder holder, int? holdSeconds = null) =>
        this.leases.TakeAsync(Take(holder, null, holdSeconds), CancellationToken.None);

    private Task<LeaseView> PollAsync(LeaseView lease, LeaseHolder holder) =>
        this.leases.PollAsync("nuget", "Test.Package", lease.Lease.Id, holder, CancellationToken.None);

    private Task ReleaseAsync(LeaseView lease, LeaseHolder holder) =>
        this.leases.ReleaseAsync("nuget", "Test.Package", lease.Lease.Id, holder, CancellationToken.None);
}
