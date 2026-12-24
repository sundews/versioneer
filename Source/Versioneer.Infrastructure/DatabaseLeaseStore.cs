// --------------------------------------------------------------------------------------------------------------------
// <copyright file="DatabaseLeaseStore.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure;

using System;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Domain.Leases;

/// <summary>
/// The <see cref="ILeaseStore"/> over the server's database. Each session is one transaction that locks the package's
/// row, so leases are safe across any number of server instances (plan §12.1).
/// </summary>
public sealed class DatabaseLeaseStore : ILeaseStore
{
    private readonly VersioneerDatabase database;

    /// <summary>Initializes a new instance of the <see cref="DatabaseLeaseStore"/> class.</summary>
    /// <param name="database">The database.</param>
    public DatabaseLeaseStore(VersioneerDatabase database)
    {
        this.database = database;
    }

    /// <inheritdoc/>
    public async Task<ILeaseStoreSession> BeginAsync(CancellationToken cancellationToken)
    {
        var connection = await this.database.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var transaction = await VersioneerDatabase.BeginAsync(connection, cancellationToken).ConfigureAwait(false);
            return new DatabaseLeaseStoreSession(this.database, connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
