// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PostgresVersionStore.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure;

using System;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using Versioneer.Domain.Allocation;

/// <summary>
/// The <see cref="IVersionStore"/> over PostgreSQL. Each session is one transaction; the package row is locked with
/// <c>SELECT … FOR UPDATE</c>, so allocations are safe across any number of server instances (plan §12.1). Uses no
/// session state, so it works behind PgBouncer in transaction mode.
/// </summary>
public sealed class PostgresVersionStore : IVersionStore
{
    private readonly NpgsqlDataSource dataSource;

    /// <summary>Initializes a new instance of the <see cref="PostgresVersionStore"/> class.</summary>
    /// <param name="dataSource">The data source.</param>
    public PostgresVersionStore(NpgsqlDataSource dataSource)
    {
        this.dataSource = dataSource;
    }

    /// <inheritdoc/>
    public async Task<IVersionStoreSession> BeginAsync(CancellationToken cancellationToken)
    {
        var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            return new PostgresVersionStoreSession(connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
