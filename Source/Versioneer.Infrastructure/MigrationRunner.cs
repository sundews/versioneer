// --------------------------------------------------------------------------------------------------------------------
// <copyright file="MigrationRunner.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Applies the embedded SQL migrations of the database's provider in name order. All pending migrations run in one
/// transaction under a lock of the database, so when several instances start at once only one migrates and the others
/// wait (plan §12.1).
/// </summary>
public static class MigrationRunner
{
    private const string ResourcePrefix = "Versioneer.Migrations.";

    /// <summary>Gets the names of the embedded migrations, in the order they are applied.</summary>
    /// <param name="provider">The provider.</param>
    /// <returns>The names.</returns>
    public static IReadOnlyList<string> Migrations(DatabaseProvider provider) =>
    [
        .. typeof(MigrationRunner).Assembly.GetManifestResourceNames()
            .Where(x => x.StartsWith(Prefix(provider), StringComparison.Ordinal) && x.EndsWith(".sql", StringComparison.Ordinal))
            .Select(x => x[Prefix(provider).Length..^".sql".Length])
            .Order(StringComparer.Ordinal),
    ];

    /// <summary>Applies pending migrations.</summary>
    /// <param name="database">The database.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The migrations that were applied.</returns>
    public static async Task<IReadOnlyList<string>> MigrateAsync(VersioneerDatabase database, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        await using var connection = await database.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await VersioneerDatabase.BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        await database.LockAsync(connection, transaction, DatabaseLock.Migrations, cancellationToken).ConfigureAwait(false);
        await using (var create = database.Command(connection, transaction, database.Statements.CreateMigrationsTable))
        {
            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var applied = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = database.Command(connection, transaction, "select id from schema_migrations"))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                applied.Add(reader.GetString(0));
            }
        }

        var newlyApplied = new List<string>();
        foreach (var migration in Migrations(database.Provider).Where(x => !applied.Contains(x)))
        {
            foreach (var batch in database.Batches(ReadMigration(database.Provider, migration)))
            {
                // Not through Command: a migration has no parameters, and "$$" in it is PostgreSQL's quote.
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
#pragma warning disable CA2100 // The migrations are embedded in this assembly.
                command.CommandText = batch;
#pragma warning restore CA2100
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var insert = database.Command(connection, transaction, "insert into schema_migrations (id) values ($1)", migration);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            newlyApplied.Add(migration);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return newlyApplied;
    }

    private static string Prefix(DatabaseProvider provider) => $"{ResourcePrefix}{provider}.";

    private static string ReadMigration(DatabaseProvider provider, string name)
    {
        using var stream = typeof(MigrationRunner).Assembly.GetManifestResourceStream(Prefix(provider) + name + ".sql")
            ?? throw new InvalidOperationException($"Migration {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
