// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LeaseRecord.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Leases;

using System;

/// <summary>
/// A lease on a package (ADR 0022): a place in its waiting line, then the one critical section in which a build finds
/// its release base and allocates the next stable version.
/// </summary>
/// <param name="Id">The lease's ID.</param>
/// <param name="PackageId">The package.</param>
/// <param name="Fence">The fencing number: per package, increasing; the waiting line's order.</param>
/// <param name="State">The state.</param>
/// <param name="EndReason">Why it ended, when it has.</param>
/// <param name="HoldSeconds">How long it may be held once acquired, capped by the server.</param>
/// <param name="QueuedAt">When it was taken (UTC, database clock).</param>
/// <param name="AcquiredAt">When it became held, or <c>null</c>.</param>
/// <param name="RenewedAt">When it was last renewed, or polled while waiting.</param>
/// <param name="ExpiresAt">When it lapses without a renewal (held) or a poll (waiting).</param>
/// <param name="HoldUntil">When a held lease ends whatever the renewals: <see cref="AcquiredAt"/> plus the hold time.</param>
/// <param name="EndedAt">When it ended, or <c>null</c>.</param>
/// <param name="HolderSubject">The subject of the workload identity that took it.</param>
/// <param name="HolderRepository">The workload's repository, or <c>null</c>.</param>
/// <param name="RunIdentity">The CI run that took it, or <c>null</c>.</param>
/// <param name="RunAttempt">The run's attempt, as the client sent it, or <c>null</c>.</param>
/// <param name="Stage">The stage of the build.</param>
/// <param name="Commit">The commit the build is built from, or <c>null</c>.</param>
/// <param name="BaseSet">Whether the holder stored its release base (also when there is none yet).</param>
/// <param name="BaseVersion">The release base: the highest stable version on the commit's history, or <c>null</c>.</param>
/// <param name="BaseCommit">The release base's commit, or <c>null</c>.</param>
/// <param name="AllocationId">The allocation made with it, or <c>null</c>.</param>
/// <param name="Hotfix">
/// Whether the holder builds a hotfix of the release base (ADR 0023): the next patch in the base's room, set with the base.
/// </param>
public sealed record LeaseRecord(
    Guid Id,
    long PackageId,
    long Fence,
    LeaseState State,
    LeaseEndReason? EndReason,
    int HoldSeconds,
    DateTime QueuedAt,
    DateTime? AcquiredAt,
    DateTime RenewedAt,
    DateTime ExpiresAt,
    DateTime? HoldUntil,
    DateTime? EndedAt,
    string HolderSubject,
    string? HolderRepository,
    string? RunIdentity,
    string? RunAttempt,
    string Stage,
    string? Commit,
    bool BaseSet,
    string? BaseVersion,
    string? BaseCommit,
    long? AllocationId,
    bool Hotfix = false)
{
    /// <summary>Gets a value indicating whether the lease is waiting or held.</summary>
    public bool IsLive => this.State != LeaseState.Ended;

    /// <summary>
    /// Gets a value indicating whether the lease belongs to a caller: the same subject, and the same run when the lease
    /// recorded one.
    /// </summary>
    /// <param name="holder">The caller.</param>
    /// <returns><c>true</c> if it does.</returns>
    public bool IsOwnedBy(LeaseHolder holder)
    {
        ArgumentNullException.ThrowIfNull(holder);
        return string.Equals(this.HolderSubject, holder.Subject, StringComparison.Ordinal)
            && (this.RunIdentity == null || string.Equals(this.RunIdentity, holder.RunIdentity, StringComparison.Ordinal));
    }
}
