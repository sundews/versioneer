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
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

/// <summary>
/// Applies the embedded SQL migrations in name order. All pending migrations run in one transaction under a
/// transaction-level advisory lock, so when several instances start at once only one migrates and the others wait
/// (plan §12.1). A transaction-level lock also works behind PgBouncer in transaction mode.
/// </summary>
public static class MigrationRunner
{
    private const string ResourcePrefix = "Versioneer.Migrations.";

    // Arbitrary, fixed key for pg_advisory_xact_lock: "versioneer" in a 64-bit number.
    private const long AdvisoryLockKey = 0x76657273696F6E;

    /// <summary>Gets the names of the embedded migrations, in the order they are applied.</summary>
    public static IReadOnlyList<string> Migrations { get; } = typeof(MigrationRunner).Assembly
        .GetManifestResourceNames()
        .Where(x => x.StartsWith(ResourcePrefix, StringComparison.Ordinal) && x.EndsWith(".sql", StringComparison.Ordinal))
        .Select(x => x[ResourcePrefix.Length..^".sql".Length])
        .Order(StringComparer.Ordinal)
        .ToList();

    /// <summary>Applies pending migrations.</summary>
    /// <param name="dataSource">The data source.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The migrations that were applied.</returns>
    public static async Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, $"select pg_advisory_xact_lock({AdvisoryLockKey})", cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(
            connection,
            transaction,
            "create table if not exists schema_migrations (id text primary key, applied_at timestamptz not null default now())",
            cancellationToken).ConfigureAwait(false);

        var applied = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = new NpgsqlCommand("select id from schema_migrations", connection, transaction))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                applied.Add(reader.GetString(0));
            }
        }

        var newlyApplied = new List<string>();
        foreach (var migration in Migrations.Where(x => !applied.Contains(x)))
        {
            await ExecuteAsync(connection, transaction, ReadMigration(migration), cancellationToken).ConfigureAwait(false);
            await using var insert = new NpgsqlCommand("insert into schema_migrations (id) values ($1)", connection, transaction);
            insert.Parameters.Add(new NpgsqlParameter { Value = migration });
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            newlyApplied.Add(migration);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return newlyApplied;
    }

    private static string ReadMigration(string name)
    {
        using var stream = typeof(MigrationRunner).Assembly.GetManifestResourceStream(ResourcePrefix + name + ".sql")
            ?? throw new InvalidOperationException($"Migration {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
