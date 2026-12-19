// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LeaseLine.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Leases;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Domain.Allocation;

/// <summary>
/// A package's live leases, read under the package lock (ADR 0022). Loading applies expiry and promotion lazily: a held
/// lease past its expiry or its hold time ends, a waiting entry that wasn't polled within the expiry time is dropped,
/// and when no live lease is held the oldest waiting entry becomes held. Changes are written by <see cref="SaveAsync"/>.
/// </summary>
public sealed class LeaseLine
{
    private readonly List<LeaseRecord> leases;
    private readonly HashSet<Guid> changed = [];
    private readonly HashSet<Guid> added = [];
    private readonly LeaseSettings settings;
    private readonly DateTime now;

    private LeaseLine(List<LeaseRecord> leases, LeaseSettings settings, DateTime now)
    {
        this.leases = leases;
        this.settings = settings;
        this.now = now;
    }

    /// <summary>Gets the live held lease, or <c>null</c>.</summary>
    public LeaseRecord? Held => this.leases.FirstOrDefault(x => x.State == LeaseState.Held);

    /// <summary>Gets the leases loaded or added, live or ended by this queue, in fence order.</summary>
    public IReadOnlyList<LeaseRecord> Leases => this.leases;

    /// <summary>Loads the package's live leases and applies expiry and promotion.</summary>
    /// <param name="session">The session, holding the package lock.</param>
    /// <param name="packageId">The package.</param>
    /// <param name="now">The current time (UTC, database clock).</param>
    /// <param name="settings">The lease times.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The queue.</returns>
    public static async Task<LeaseLine> LoadAsync(IVersionStoreSession session, long packageId, DateTime now, LeaseSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(settings);
        var live = await session.GetLiveLeasesAsync(packageId, cancellationToken).ConfigureAwait(false);
        var queue = new LeaseLine([.. live.OrderBy(x => x.Fence)], settings, now);
        queue.Evaluate();
        return queue;
    }

    /// <summary>Finds a lease loaded or added by this queue.</summary>
    /// <param name="id">The lease's ID.</param>
    /// <returns>The lease, or <c>null</c> when it isn't live (or wasn't ended by this queue).</returns>
    public LeaseRecord? Find(Guid id) => this.leases.FirstOrDefault(x => x.Id == id);

    /// <summary>Gets a lease's place in the waiting line.</summary>
    /// <param name="lease">The lease.</param>
    /// <returns>0 when held or ended, otherwise the number of live leases ahead of it.</returns>
    public int Position(LeaseRecord lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        return lease.State != LeaseState.Waiting ? 0 : this.leases.Count(x => x.IsLive && x.Fence < lease.Fence);
    }

    /// <summary>Adds a new lease at the end of the waiting line; it is held at once when nothing is ahead of it.</summary>
    /// <param name="lease">The lease, waiting.</param>
    /// <returns>The lease as it is now.</returns>
    public LeaseRecord Add(LeaseRecord lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        this.leases.Add(lease);
        this.added.Add(lease.Id);
        this.Promote();
        return this.Find(lease.Id)!;
    }

    /// <summary>Keeps a live lease alive: a renewal of a held lease, or a poll of a waiting one.</summary>
    /// <param name="lease">The lease.</param>
    /// <returns>The lease as it is now.</returns>
    public LeaseRecord Renew(LeaseRecord lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        return this.Replace(lease with { RenewedAt = this.now, ExpiresAt = this.now + this.settings.Expiry });
    }

    /// <summary>Stores the release base on a held lease, and renews it.</summary>
    /// <param name="lease">The lease.</param>
    /// <param name="baseVersion">The normalized base version, or <c>null</c> before the first release.</param>
    /// <param name="baseCommit">The base's commit, or <c>null</c>.</param>
    /// <param name="hotfix">Whether the holder builds a hotfix of the base (ADR 0023).</param>
    /// <returns>The lease as it is now.</returns>
    public LeaseRecord SetBase(LeaseRecord lease, string? baseVersion, string? baseCommit, bool hotfix = false)
    {
        ArgumentNullException.ThrowIfNull(lease);
        return this.Replace(lease with
        {
            BaseSet = true,
            BaseVersion = baseVersion,
            BaseCommit = baseCommit,
            Hotfix = hotfix,
            RenewedAt = this.now,
            ExpiresAt = this.now + this.settings.Expiry,
        });
    }

    /// <summary>Ends a live lease, and promotes the next waiting entry when it was held.</summary>
    /// <param name="lease">The lease.</param>
    /// <param name="reason">Why.</param>
    /// <param name="allocationId">The allocation made with it, if any.</param>
    /// <returns>The lease as it is now.</returns>
    public LeaseRecord End(LeaseRecord lease, LeaseEndReason reason, long? allocationId = null)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var ended = this.Replace(lease with { State = LeaseState.Ended, EndReason = reason, EndedAt = this.now, AllocationId = allocationId ?? lease.AllocationId });
        this.Promote();
        return ended;
    }

    /// <summary>
    /// Writes the changes: ended leases first, then the other changes, then new leases, so the package never has two
    /// held leases at a time (the database allows only one).
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task SaveAsync(IVersionStoreSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var updates = this.leases.Where(x => this.changed.Contains(x.Id) && !this.added.Contains(x.Id)).OrderBy(x => x.State == LeaseState.Ended ? 0 : 1).ThenBy(x => x.Fence);
        foreach (var lease in updates)
        {
            await session.UpdateLeaseAsync(lease, cancellationToken).ConfigureAwait(false);
        }

        foreach (var lease in this.leases.Where(x => this.added.Contains(x.Id)))
        {
            await session.AddLeaseAsync(lease, cancellationToken).ConfigureAwait(false);
        }

        this.changed.Clear();
        this.added.Clear();
    }

    private void Evaluate()
    {
        foreach (var lease in this.leases.Where(x => x.IsLive).ToList())
        {
            if (lease.State == LeaseState.Held && lease.HoldUntil is { } holdUntil && this.now >= holdUntil)
            {
                this.Replace(lease with { State = LeaseState.Ended, EndReason = LeaseEndReason.Abandoned, EndedAt = this.now });
            }
            else if (this.now >= lease.ExpiresAt)
            {
                this.Replace(lease with { State = LeaseState.Ended, EndReason = lease.State == LeaseState.Held ? LeaseEndReason.Expired : LeaseEndReason.Dropped, EndedAt = this.now });
            }
        }

        this.Promote();
    }

    private void Promote()
    {
        if (this.Held != null || this.leases.Where(x => x.State == LeaseState.Waiting).MinBy(x => x.Fence) is not { } next)
        {
            return;
        }

        this.Replace(next with
        {
            State = LeaseState.Held,
            AcquiredAt = this.now,
            RenewedAt = this.now,
            ExpiresAt = this.now + this.settings.Expiry,
            HoldUntil = this.now + TimeSpan.FromSeconds(next.HoldSeconds),
        });
    }

    private LeaseRecord Replace(LeaseRecord lease)
    {
        var index = this.leases.FindIndex(x => x.Id == lease.Id);
        this.leases[index] = lease;
        this.changed.Add(lease.Id);
        return lease;
    }
}
