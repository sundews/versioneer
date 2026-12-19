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
using NuGet.Versioning;
using TUnit.Core;
using Versioneer.Development.Testing;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Leases;
using Versioneer.Domain.Versioning;

/// <summary>
/// The package lease (ADR 0022): the waiting line, expiry, renewal and release, the release base stored on the lease,
/// and allocations made with it, and the hotfix previews of prereleases, which take no lease (ADR 0023). The bump rules
/// from a stored base are also cases in <c>Spec/bump-vectors.json</c> (<c>lease-base/*</c>, <c>patch-step/*</c>).
/// </summary>
public sealed class LeaseTests : IDisposable
{
    private const string CommitA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string CommitB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private static readonly DateTime Start = new(2026, 12, 15, 10, 20, 30, DateTimeKind.Utc);
    private static readonly LeaseHolder First = new("oidc:github:acme/tool", "acme/tool", "oidc:github:acme/tool/1");
    private static readonly LeaseHolder Second = new("oidc:github:acme/tool", "acme/tool", "oidc:github:acme/tool/2");
    private static readonly LeaseHolder Third = new("oidc:github:acme/tool", "acme/tool", "oidc:github:acme/tool/3");
    private readonly InMemoryVersionStore store = new() { UtcNow = Start };
    private readonly NextVersionService versions;
    private readonly LeaseService leases;

    public LeaseTests()
    {
        this.versions = new NextVersionService(this.store, EcosystemRegistry.Default);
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
    public async Task The_release_base_is_set_once_while_the_lease_is_held()
    {
        var first = await this.TakeAsync(First);
        var second = await this.TakeAsync(Second);

        var waiting = () => this.SetBaseAsync(second, Second, "1.2.0", CommitA);
        (await waiting.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.LeaseNotHeld);

        var set = await this.SetBaseAsync(first, First, "1.2", CommitA.ToUpperInvariant());
        var same = await this.SetBaseAsync(first, First, "1.2.0", CommitA);
        set.Lease.BaseSet.Should().BeTrue();
        set.Lease.BaseVersion.Should().Be("1.2.0");
        set.Lease.BaseCommit.Should().Be(CommitA);
        same.Lease.Should().BeEquivalentTo(set.Lease);

        var other = () => this.SetBaseAsync(first, First, "1.3.0", CommitB);
        var none = () => this.SetBaseAsync(first, First, null, null);
        var prerelease = () => this.SetBaseAsync(second, Second, "1.3.0-beta", null);
        (await other.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.LeaseBaseConflict);
        (await none.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.LeaseBaseConflict);
        (await prerelease.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.InvalidRequest);

        await this.ReleaseAsync(first, First);
        var ended = () => this.SetBaseAsync(first, First, "1.2.0", CommitA);
        (await ended.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.LeaseEnded);
    }

    [Test]
    public async Task Allocating_with_the_lease_bumps_the_stored_base_and_ends_the_lease()
    {
        this.Seed("1.2.4", CommitA);
        this.Seed("2.0.3", CommitB);
        var first = await this.TakeAsync(First);
        var second = await this.TakeAsync(Second);
        await this.SetBaseAsync(first, First, "1.2.4", CommitA);

        var result = await this.NextAsync(First, first, Bump.Minor);

        result.Version.Should().Be("1.3.0");
        var ended = (await this.PollAsync(first, First)).Lease;
        ended.EndReason.Should().Be(LeaseEndReason.Allocated);
        ended.AllocationId.Should().NotBeNull();
        (await this.PollAsync(second, Second)).Lease.State.Should().Be(LeaseState.Held);
    }

    [Test]
    public async Task A_calendar_scheme_ignores_the_analysis_bump_with_a_release_base_but_not_without_a_lease()
    {
        var first = await this.TakeAsync(First);
        await this.SetBaseAsync(first, First, null, null);
        var calendar = Stable(First) with { Scheme = "calendar:YYYY.MM.N", Base = null, Bump = Bump.Patch };

        var result = await this.versions.NextAsync(calendar with { LeaseId = first.Lease.Id }, CancellationToken.None);
        var withoutLease = () => this.versions.NextAsync(calendar with { RunIdentity = "deploy-key-run", Actor = "key:release" }, CancellationToken.None);

        result.Version.Should().Be("2026.12.0", "the line follows the date; the bump of vnr conclude is ignored");
        (await this.PollAsync(first, First)).Lease.EndReason.Should().Be(LeaseEndReason.Allocated);
        (await withoutLease.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.OperationNotSupportedForScheme);
    }

    [Test]
    public async Task A_lost_lease_fails_the_allocation_with_LeaseLost()
    {
        var first = await this.TakeAsync(First);
        var second = await this.TakeAsync(Second);
        await this.SetBaseAsync(first, First, null, null);

        var waiting = () => this.NextAsync(Second, second, Bump.None);
        var foreign = () => this.NextAsync(Second, first, Bump.None);
        (await waiting.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.LeaseLost);
        (await foreign.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.LeaseLost);

        this.store.UtcNow = Start.AddSeconds(60);
        await this.PollAsync(second, Second);
        this.store.UtcNow = Start.AddSeconds(121);
        var lapsed = () => this.NextAsync(First, first, Bump.None);
        (await lapsed.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.LeaseLost);

        await this.PollAsync(second, Second);
        await this.SetBaseAsync(second, Second, null, null);
        (await this.NextAsync(Second, second, Bump.None)).Version.Should().Be("1.0.0");
        var ended = () => this.NextAsync(Third, second, Bump.None);
        (await ended.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.LeaseLost);
    }

    [Test]
    public async Task Stable_versions_without_a_lease_wait_while_another_run_holds_it_but_prereleases_do_not()
    {
        await this.TakeAsync(First);

        var next = () => this.versions.NextAsync(Stable(Second), CancellationToken.None);
        var record = () => this.versions.RecordAsync(new RecordVersionRequest("nuget", "Test.Package", "1.0.0", "three-part", RunIdentity: Second.RunIdentity, Actor: Second.Subject), CancellationToken.None);
        var held = (await next.Should().ThrowAsync<VersioningException>()).Which;
        held.Error.Should().Be(VersioningError.LeaseHeld);
        held.RetryAfter.Should().Be(NextVersionService.LeaseHeldRetryAfter);
        (await record.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.LeaseHeld);

        (await this.versions.NextAsync(Stable(Second) with { IsStable = false, Stage = "dev" }, CancellationToken.None)).Allocated.Should().BeFalse();
        (await this.versions.NextAsync(Stable(First), CancellationToken.None)).Version.Should().Be("1.0.0", "the holder's own run may allocate without naming its lease");
    }

    [Test]
    public async Task Recording_with_the_lease_ends_it_and_a_taken_version_keeps_it()
    {
        this.Seed("1.2.4", CommitA);
        var first = await this.TakeAsync(First);

        var taken = () => this.RecordAsync(First, first, "1.2.4");
        (await taken.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.VersionExists);
        (await this.PollAsync(first, First)).Lease.State.Should().Be(LeaseState.Held);

        var recorded = await this.RecordAsync(First, first, "1.5.0");
        recorded.Version.Should().Be("1.5.0");
        (await this.PollAsync(first, First)).Lease.EndReason.Should().Be(LeaseEndReason.Allocated);
    }

    [Test]
    public async Task A_rerun_gets_its_version_back_and_ends_its_new_lease()
    {
        var first = await this.TakeAsync(First);
        await this.SetBaseAsync(first, First, null, null);
        var allocated = await this.NextAsync(First, first, Bump.None);

        var rerun = await this.TakeAsync(First);
        await this.SetBaseAsync(rerun, First, "0.0.0", CommitA);
        var again = await this.NextAsync(First, rerun, Bump.Minor);

        rerun.Lease.Id.Should().NotBe(first.Lease.Id);
        again.Version.Should().Be(allocated.Version);
        again.Reused.Should().BeTrue();
        (await this.PollAsync(rerun, First)).Lease.EndReason.Should().Be(LeaseEndReason.Allocated);
    }

    [Test]
    public async Task An_older_commit_after_a_newer_release_is_refused_and_a_maintenance_line_is_allowed()
    {
        this.Seed("18.0.4", CommitA);
        this.Seed("19.0.0", CommitB);

        // C2 released 19.0.1 on top of 19.0.0; C1 (whose history ends at 19.0.0) comes after it.
        var c2 = await this.TakeAsync(First);
        await this.SetBaseAsync(c2, First, "19.0.0", CommitB);
        (await this.NextAsync(First, c2, Bump.None)).Version.Should().Be("19.0.1");
        var c1 = await this.TakeAsync(Second);
        await this.SetBaseAsync(c1, Second, "19.0.0", CommitB);
        var outOfOrder = () => this.NextAsync(Second, c1, Bump.None);
        (await outOfOrder.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.OutOfOrder);
        (await this.PollAsync(c1, Second)).Lease.State.Should().Be(LeaseState.Held, "a refused allocation leaves the lease to release");

        await this.ReleaseAsync(c1, Second);
        var maintenance = await this.TakeAsync(Third);
        await this.SetBaseAsync(maintenance, Third, "18.0.4", CommitA);
        (await this.NextAsync(Third, maintenance, Bump.None)).Version.Should().Be("18.0.5");
    }

    [Test]
    public async Task A_hotfix_gets_the_next_patch_of_its_base_and_a_rerun_gets_it_back()
    {
        this.Seed("1.3.10", CommitA);
        this.Seed("1.3.20", CommitB);
        this.store.SetPatchStep(Key, 10);

        var first = await this.TakeAsync(First);
        var set = await this.SetBaseAsync(first, First, "1.3.10", CommitA, hotfix: true);
        var hotfix = await this.NextAsync(First, first, Bump.Patch);
        var rerun = await this.TakeAsync(First);
        await this.SetBaseAsync(rerun, First, "1.3.10", CommitA, hotfix: true);
        var again = await this.NextAsync(First, rerun, Bump.None);

        first.PatchStep.Should().Be(10, "the holder looks for a hotfix only with a step above 1");
        set.Lease.Hotfix.Should().BeTrue();
        hotfix.Version.Should().Be("1.3.11");
        hotfix.Hotfix.Should().BeTrue();
        hotfix.LineMoved.Should().BeFalse();
        again.Version.Should().Be("1.3.11");
        again.Reused.Should().BeTrue();
        again.Hotfix.Should().BeTrue();
    }

    [Test]
    public async Task A_hotfix_needs_a_base_room_and_the_same_flag_when_set_again()
    {
        this.Seed("1.3.10", CommitA);
        var first = await this.TakeAsync(First);

        var stepOne = () => this.SetBaseAsync(first, First, "1.3.10", CommitA, hotfix: true);
        var noBase = () => this.SetBaseAsync(first, First, null, null, hotfix: true);
        (await stepOne.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.HotfixNotAllowed);
        (await noBase.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.HotfixNotAllowed);
        first.PatchStep.Should().Be(1);

        this.store.SetPatchStep(Key, 10);
        await this.SetBaseAsync(first, First, "1.3.10", CommitA, hotfix: true);
        var ordinary = () => this.SetBaseAsync(first, First, "1.3.10", CommitA);
        (await ordinary.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.LeaseBaseConflict);

        // The step went back to 1 after the base was set: no room any more.
        this.store.SetPatchStep(Key, 1);
        var allocate = () => this.NextAsync(First, first, Bump.None);
        (await allocate.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.HotfixNotAllowed);
    }

    [Test]
    public async Task Main_continues_above_the_hotfixes_of_its_base_and_a_second_hotfix_branch_is_refused()
    {
        this.Seed("1.3.10", CommitA);
        this.Seed("1.3.11", CommitB);
        this.store.SetPatchStep(Key, 10);
        this.store.SeedObservation(Key, NuGetVersion.Parse("1.3.12-beta"));

        var main = await this.TakeAsync(First);
        await this.SetBaseAsync(main, First, "1.3.10", CommitA);
        (await this.NextAsync(First, main, Bump.None)).Version.Should().Be("1.3.20");

        var second = await this.TakeAsync(Second);
        await this.SetBaseAsync(second, Second, "1.3.10", CommitA, hotfix: true);
        var taken = () => this.NextAsync(Second, second, Bump.None);
        var refused = (await taken.Should().ThrowAsync<VersioningException>()).Which;
        refused.Error.Should().Be(VersioningError.HotfixRoomTaken);
        refused.Message.Should().Contain("1.3.11").And.Contain("Build the hotfix from a commit that contains").And.NotContain("1.3.12-beta");
    }

    [Test]
    public async Task An_observed_version_in_the_room_takes_it()
    {
        this.Seed("1.3.10", CommitA);
        this.Seed("1.3.20", CommitB);
        this.store.SetPatchStep(Key, 10);
        this.store.SeedObservation(Key, NuGetVersion.Parse("1.3.15"));

        var first = await this.TakeAsync(First);
        await this.SetBaseAsync(first, First, "1.3.10", CommitA, hotfix: true);
        var act = () => this.NextAsync(First, first, Bump.None);

        (await act.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.HotfixRoomTaken);
    }

    [Test]
    public async Task A_prerelease_with_a_hotfix_base_previews_the_next_patch_in_its_room_and_a_rerun_gets_the_same_version()
    {
        this.Seed("1.3.10", CommitA);
        this.Seed("1.3.20", CommitB);
        this.store.SetPatchStep(Key, 10);
        this.store.SeedObservation(Key, NuGetVersion.Parse("1.3.11-u20261201-101010-dev"));

        var preview = await this.versions.NextAsync(HotfixPreview("1.3.10"), CancellationToken.None);
        var rerun = await this.versions.NextAsync(HotfixPreview("1.3.10"), CancellationToken.None);
        var ordinary = await this.versions.NextAsync(HotfixPreview("1.3.10") with { HotfixBase = null, HotfixBaseCommit = null }, CancellationToken.None);

        preview.FullVersion.Should().Be("1.3.11-pre-dev", "a prerelease in the room doesn't take it");
        preview.Hotfix.Should().BeTrue();
        preview.Allocated.Should().BeFalse();
        preview.LineMoved.Should().BeFalse();
        preview.Line.Should().Be("1.3");
        preview.CurrentLine.Should().Be("1.3");
        rerun.FullVersion.Should().Be(preview.FullVersion);
        rerun.Hotfix.Should().BeTrue();
        ordinary.FullVersion.Should().Be("1.3.30-pre-dev");
        ordinary.Hotfix.Should().BeFalse();
        this.store.GetLeases(Key).Should().BeEmpty("a prerelease takes no lease");
    }

    [Test]
    public async Task A_prerelease_hotfix_is_refused_when_its_room_is_full_or_holds_a_stable_version()
    {
        this.Seed("1.3.10", CommitA);
        this.Seed("1.3.19", CommitA);
        this.Seed("1.3.20", CommitB);
        this.store.SetPatchStep(Key, 10);
        this.store.SeedObservation(Key, NuGetVersion.Parse("1.3.21"));

        var full = () => this.versions.NextAsync(HotfixPreview("1.3.19"), CancellationToken.None);
        var taken = () => this.versions.NextAsync(HotfixPreview("1.3.10"), CancellationToken.None);
        var observed = () => this.versions.NextAsync(HotfixPreview("1.3.20"), CancellationToken.None);

        (await full.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.HotfixRoomFull);
        var refused = (await taken.Should().ThrowAsync<VersioningException>()).Which;
        refused.Error.Should().Be(VersioningError.HotfixRoomTaken);
        refused.Message.Should().Contain("1.3.19").And.Contain("build it with --hotfix false").And.NotContain("vnr prepare");
        (await observed.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.HotfixRoomTaken, "an observed stable version takes the room too");
    }

    [Test]
    public async Task A_prerelease_hotfix_needs_a_step_and_three_part_and_previews_an_unknown_base_as_an_ordinary_build()
    {
        this.Seed("1.3.10", CommitA);
        this.Seed("1.3.20", CommitB);
        var stepOne = () => this.versions.NextAsync(HotfixPreview("1.3.10"), CancellationToken.None);
        (await stepOne.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.HotfixNotAllowed);

        this.store.SetPatchStep(Key, 10);
        var unknown = await this.versions.NextAsync(HotfixPreview("1.3.5"), CancellationToken.None);
        var prerelease = () => this.versions.NextAsync(HotfixPreview("1.3.10-beta"), CancellationToken.None);
        var badCommit = () => this.versions.NextAsync(HotfixPreview("1.3.10") with { HotfixBaseCommit = "abc123" }, CancellationToken.None);
        var commitOnly = () => this.versions.NextAsync(HotfixPreview("1.3.10") with { HotfixBase = null }, CancellationToken.None);
        var stable = () => this.versions.NextAsync(Stable(First) with { HotfixBase = "1.3.10" }, CancellationToken.None);
        unknown.Hotfix.Should().BeFalse("a base only a git tag knows is previewed as an ordinary build, not refused");
        unknown.FullVersion.Should().Be("1.3.30-pre-dev");
        (await prerelease.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.InvalidRequest);
        (await badCommit.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.InvalidRequest);
        (await commitOnly.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.InvalidRequest);
        var refused = (await stable.Should().ThrowAsync<VersioningException>()).Which;
        refused.Error.Should().Be(VersioningError.InvalidRequest);
        refused.Message.Should().Contain("A stable request can't carry a hotfix base");

        var calendarKey = new PackageKey("nuget", "Calendar.Package", "calendar.package");
        var calendar = VersioningScheme.Parse("calendar:YYYY.MM.N");
        this.store.SeedPackage(calendarKey, calendar, calendar.LineOf(NuGetVersion.Parse("2026.12.0")), false, 10);
        this.store.SeedAllocation(calendarKey, NuGetVersion.Parse("2026.12.0"), calendar, CommitA);
        var notThreePart = () => this.versions.NextAsync(HotfixPreview("2026.12.0") with { Name = "Calendar.Package", Scheme = null, Base = null }, CancellationToken.None);
        (await notThreePart.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.HotfixNotAllowed);
    }

    [Test]
    public async Task A_prerelease_with_a_hotfix_base_and_a_new_line_is_an_ordinary_preview_of_it()
    {
        this.Seed("1.3.10", CommitA);
        this.Seed("1.3.20", CommitB);
        this.store.SetPatchStep(Key, 10);

        var minor = await this.versions.NextAsync(HotfixPreview("1.3.10") with { Bump = Bump.Minor }, CancellationToken.None);
        var newerBase = await this.versions.NextAsync(HotfixPreview("1.3.10") with { Base = "2.0" }, CancellationToken.None);
        var patch = await this.versions.NextAsync(HotfixPreview("1.3.10") with { Bump = Bump.Patch }, CancellationToken.None);

        minor.FullVersion.Should().Be("1.4.0-pre-dev");
        minor.Hotfix.Should().BeFalse();
        newerBase.FullVersion.Should().Be("2.0.0-pre-dev");
        newerBase.Hotfix.Should().BeFalse();
        patch.FullVersion.Should().Be("1.3.11-pre-dev", "a hotfix is a patch anyway");
        patch.Hotfix.Should().BeTrue();
    }

    [Test]
    public async Task A_build_without_a_release_base_is_refused_once_the_package_has_releases()
    {
        this.Seed("1.2.4", CommitA);
        var first = await this.TakeAsync(First);
        await this.SetBaseAsync(first, First, null, null);

        var act = () => this.NextAsync(First, first, Bump.None);

        (await act.Should().ThrowAsync<VersioningException>()).Which.Message.Should().Contain("import the tags with their commits");
    }

    [Test]
    public async Task A_lease_on_a_prerelease_is_rejected()
    {
        var first = await this.TakeAsync(First);

        var act = () => this.versions.NextAsync(Stable(First) with { IsStable = false, Stage = "dev", LeaseId = first.Lease.Id }, CancellationToken.None);

        (await act.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.InvalidRequest);
    }

    [Test]
    public async Task Commit_is_stored_in_lower_case_with_stable_allocations_and_records_but_not_prereleases()
    {
        var stable = await this.versions.NextAsync(Stable(First) with { Commit = CommitA.ToUpperInvariant() }, CancellationToken.None);
        var rerun = await this.versions.NextAsync(Stable(First), CancellationToken.None);
        var preview = await this.versions.NextAsync(Stable(Second) with { Stage = "dev", IsStable = false, Commit = CommitB }, CancellationToken.None);
        var recorded = await this.versions.RecordAsync(new RecordVersionRequest("nuget", "Test.Package", "1.2.7", "three-part", Commit: CommitB), CancellationToken.None);

        stable.Commit.Should().Be(CommitA);
        rerun.Commit.Should().Be(CommitA, "a re-run gets the allocation back, with its commit");
        preview.Commit.Should().BeNull();
        recorded.Commit.Should().Be(CommitB);
    }

    [Test]
    [Arguments("abc123")]
    [Arguments("gggggggggggggggggggggggggggggggggggggggg")]
    [Arguments("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task Abbreviated_or_malformed_commits_are_rejected(string commit)
    {
        var next = () => this.versions.NextAsync(Stable(First) with { Commit = commit }, CancellationToken.None);
        var take = () => this.leases.TakeAsync(new TakeLeaseRequest("nuget", "Test.Package", First, "production", commit, null, null, null), CancellationToken.None);

        (await next.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.InvalidRequest);
        (await take.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.InvalidRequest);
    }

    private static NextVersionRequest Stable(LeaseHolder holder) =>
        new("nuget", "Test.Package", "three-part", "1.0", Bump.None, "production", true, RunIdentity: holder.RunIdentity, Actor: holder.Subject);

    private static NextVersionRequest HotfixPreview(string hotfixBase) =>
        Stable(Second) with { Base = null, IsStable = false, Stage = "dev", PrereleaseFormat = "pre-{Stage}", HotfixBase = hotfixBase, HotfixBaseCommit = CommitA };

    private void Seed(string version, string commit)
    {
        var parsed = NuGetVersion.Parse(version);
        this.store.SeedPackage(Key, VersioningScheme.ThreePart, VersioningScheme.ThreePart.LineOf(parsed), false);
        this.store.SeedAllocation(Key, parsed, VersioningScheme.ThreePart, commit);
    }

    private Task<LeaseView> TakeAsync(LeaseHolder holder, int? holdSeconds = null) =>
        this.leases.TakeAsync(new TakeLeaseRequest("nuget", "Test.Package", holder, "production", null, null, holdSeconds, null), CancellationToken.None);

    private Task<LeaseView> PollAsync(LeaseView lease, LeaseHolder holder) =>
        this.leases.PollAsync("nuget", "Test.Package", lease.Lease.Id, holder, CancellationToken.None);

    private Task ReleaseAsync(LeaseView lease, LeaseHolder holder) =>
        this.leases.ReleaseAsync("nuget", "Test.Package", lease.Lease.Id, holder, CancellationToken.None);

    private Task<LeaseView> SetBaseAsync(LeaseView lease, LeaseHolder holder, string? version, string? commit, bool hotfix = false) =>
        this.leases.SetBaseAsync("nuget", "Test.Package", lease.Lease.Id, holder, version, commit, hotfix, CancellationToken.None);

    private Task<NextVersionResult> NextAsync(LeaseHolder holder, LeaseView lease, Bump bump) =>
        this.versions.NextAsync(Stable(holder) with { Bump = bump, LeaseId = lease.Lease.Id }, CancellationToken.None);

    private Task<NextVersionResult> RecordAsync(LeaseHolder holder, LeaseView lease, string version) =>
        this.versions.RecordAsync(new RecordVersionRequest("nuget", "Test.Package", version, "three-part", RunIdentity: holder.RunIdentity, Actor: holder.Subject, LeaseId: lease.Lease.Id), CancellationToken.None);
}
