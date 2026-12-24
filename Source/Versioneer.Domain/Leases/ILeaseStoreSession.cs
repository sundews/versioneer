// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ILeaseStoreSession.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Leases;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Domain.Ecosystems;

/// <summary>One transaction against the lease store.</summary>
public interface ILeaseStoreSession : IAsyncDisposable
{
    /// <summary>
    /// Locks the package until the session ends, creating it if it doesn't exist. Requests for the same package take
    /// turns; requests for different packages run in parallel, on any number of server instances (plan §12.1). Creating
    /// the package is recorded in the audit log.
    /// </summary>
    /// <param name="key">The package.</param>
    /// <param name="accountId">The account a new package is created under, or <c>null</c>.</param>
    /// <param name="actor">Who asked: the actor of the audit event of a new package.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The package's ID.</returns>
    Task<long> LockPackageAsync(PackageKey key, long? accountId, string actor, CancellationToken cancellationToken);

    /// <summary>Locks the package until the session ends, if it exists; unlike <see cref="LockPackageAsync"/> it creates none.</summary>
    /// <param name="key">The package.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The package's ID, or <c>null</c>.</returns>
    Task<long?> LockExistingPackageAsync(PackageKey key, CancellationToken cancellationToken);

    /// <summary>Gets the current time from the database clock, so all server instances agree (plan §3.5).</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The time, UTC.</returns>
    Task<DateTime> GetUtcNowAsync(CancellationToken cancellationToken);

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

    /// <summary>Writes a lease's state and times.</summary>
    /// <param name="lease">The lease.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    Task UpdateLeaseAsync(LeaseRecord lease, CancellationToken cancellationToken);

    /// <summary>Deletes the package's leases that ended before a time, except the one with the highest fencing number.</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="endedBefore">The time, UTC.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    Task DeleteEndedLeasesAsync(long packageId, DateTime endedBefore, CancellationToken cancellationToken);

    /// <summary>Commits the session.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    Task CommitAsync(CancellationToken cancellationToken);
}
