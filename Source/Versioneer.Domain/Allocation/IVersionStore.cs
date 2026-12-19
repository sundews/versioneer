// --------------------------------------------------------------------------------------------------------------------
// <copyright file="IVersionStore.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Allocation;

using System.Threading;
using System.Threading.Tasks;

/// <summary>Stores packages, allocations and observations. Implemented over PostgreSQL in Versioneer.Infrastructure.</summary>
public interface IVersionStore
{
    /// <summary>Starts a session: one database transaction for one request.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The session. Disposing it without <see cref="IVersionStoreSession.CommitAsync"/> rolls back.</returns>
    Task<IVersionStoreSession> BeginAsync(CancellationToken cancellationToken);
}
