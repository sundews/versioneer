// --------------------------------------------------------------------------------------------------------------------
// <copyright file="IVersionStoreSession.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Allocation;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Versioneer.Domain.Leases;
using Versioneer.Domain.Versioning;

/// <summary>One transaction against the version store.</summary>
public interface IVersionStoreSession : IAsyncDisposable
{
    /// <summary>
    /// Locks the package until the session ends, creating it if it doesn't exist. Requests for the same package take
    /// turns; requests for different packages run in parallel, on any number of server instances (plan §12.1).
    /// </summary>
    /// <param name="key">The package.</param>
    /// <param name="accountId">The account a new package is created under, or <c>null</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The package's state.</returns>
    Task<PackageRecord> LockPackageAsync(PackageKey key, long? accountId, CancellationToken cancellationToken);

    /// <summary>Locks the package until the session ends, if it exists; unlike <see cref="LockPackageAsync"/> it creates none.</summary>
    /// <param name="key">The package.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The package's state, or <c>null</c>.</returns>
    Task<PackageRecord?> LockExistingPackageAsync(PackageKey key, CancellationToken cancellationToken);

    /// <summary>Sets the package's scheme (ADR 0010).</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="scheme">The scheme.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    Task SetSchemeAsync(long packageId, VersioningScheme scheme, CancellationToken cancellationToken);

    /// <summary>Gets a value indicating whether a version is allocated or observed, ignoring metadata.</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="version">The version.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><c>true</c> if it exists.</returns>
    Task<bool> VersionExistsAsync(long packageId, NuGetVersion version, CancellationToken cancellationToken);

    /// <summary>Gets the current time from the database clock, so all server instances agree (plan §3.5).</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The time, UTC.</returns>
    Task<DateTime> GetUtcNowAsync(CancellationToken cancellationToken);

    /// <summary>Finds the stable allocation an earlier attempt of the same CI run got (plan §3.4).</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="runIdentity">The run identity.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The allocation, or <c>null</c>.</returns>
    Task<AllocationRecord?> FindAllocationByRunAsync(long packageId, string runIdentity, CancellationToken cancellationToken);

    /// <summary>Gets the allocated and observed versions in <c>Major.Minor</c>, prereleases included.</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="major">The major number.</param>
    /// <param name="minor">The minor number.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The versions, in no particular order.</returns>
    Task<IReadOnlyCollection<NuGetVersion>> GetKnownVersionsAsync(long packageId, int major, int minor, CancellationToken cancellationToken);

    /// <summary>Gets a value indicating whether any stable version in the line has been seen on an expected feed.</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="line">The line.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><c>true</c> if one has.</returns>
    Task<bool> IsStableVersionSeenAsync(long packageId, Line line, CancellationToken cancellationToken);

    /// <summary>
    /// Gets a value indicating whether any stable version of the package, in any line, has been seen on one of its
    /// expected feeds. Until one has, the feeds don't say whether a repeated bump was published (plan §3.3), so the
    /// 24-hour rule decides.
    /// </summary>
    /// <param name="packageId">The package.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><c>true</c> if one has.</returns>
    Task<bool> IsAnyStableVersionSeenAsync(long packageId, CancellationToken cancellationToken);

    /// <summary>Counts the stable allocations in the line since a point in time, for the rate limit.</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="line">The line.</param>
    /// <param name="since">The start of the window (UTC).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The count.</returns>
    Task<int> CountStableAllocationsAsync(long packageId, Line line, DateTime since, CancellationToken cancellationToken);

    /// <summary>Gets a value indicating whether the package has any stable allocation (ADR 0022).</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><c>true</c> if it has.</returns>
    Task<bool> HasStableAllocationAsync(long packageId, CancellationToken cancellationToken);

    /// <summary>Gets the stable allocations in <c>Major.Minor</c>, without observed versions (ADR 0022).</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="major">The major number.</param>
    /// <param name="minor">The minor number.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The versions, in no particular order.</returns>
    Task<IReadOnlyCollection<NuGetVersion>> GetAllocatedVersionsAsync(long packageId, int major, int minor, CancellationToken cancellationToken);

    /// <summary>Records a stable allocation.</summary>
    /// <param name="allocation">The allocation.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The allocation's ID.</returns>
    Task<long> AddAllocationAsync(AllocationRecord allocation, CancellationToken cancellationToken);

    /// <summary>Updates the package's line state.</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="currentLine">The current line.</param>
    /// <param name="lastBump">The last bump.</param>
    /// <param name="lastPrereleaseAt">The last prerelease timestamp.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    Task UpdatePackageAsync(long packageId, Line? currentLine, LastBump? lastBump, DateTime? lastPrereleaseAt, CancellationToken cancellationToken);

    /// <summary>Gets the package's live leases: waiting or held (ADR 0022).</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The leases, in fence order.</returns>
    Task<IReadOnlyList<LeaseRecord>> GetLiveLeasesAsync(long packageId, CancellationToken cancellationToken);

    /// <summary>Finds one of the package's leases, live or ended.</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="id">The lease's ID.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The lease, or <c>null</c>.</returns>
    Task<LeaseRecord?> FindLeaseAsync(long packageId, Guid id, CancellationToken cancellationToken);

    /// <summary>Gets the highest fencing number the package's leases have had.</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number; 0 before the first lease.</returns>
    Task<long> GetLastLeaseFenceAsync(long packageId, CancellationToken cancellationToken);

    /// <summary>Adds a lease.</summary>
    /// <param name="lease">The lease.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    Task AddLeaseAsync(LeaseRecord lease, CancellationToken cancellationToken);

    /// <summary>Writes a lease's state, times, base and allocation.</summary>
    /// <param name="lease">The lease.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    Task UpdateLeaseAsync(LeaseRecord lease, CancellationToken cancellationToken);

    /// <summary>Commits the session.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    Task CommitAsync(CancellationToken cancellationToken);
}
