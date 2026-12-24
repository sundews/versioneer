// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ILeaseStore.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Leases;

using System.Threading;
using System.Threading.Tasks;

/// <summary>Stores packages and their leases. Implemented over the server's database in Versioneer.Infrastructure.</summary>
public interface ILeaseStore
{
    /// <summary>Starts a session: one database transaction for one request.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The session. Disposing it without <see cref="ILeaseStoreSession.CommitAsync"/> rolls back.</returns>
    Task<ILeaseStoreSession> BeginAsync(CancellationToken cancellationToken);
}
