// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PostgresDatabase.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure;

using System;
using System.Data.Common;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

/// <summary>
/// PostgreSQL. Uses no session state and only transaction-level advisory locks, so it works behind PgBouncer in
/// transaction mode (plan §12.1).
/// </summary>
internal sealed class PostgresDatabase : VersioneerDatabase
{
    private static readonly SqlStatements PostgresStatements = new(
        Now: "clock_timestamp()",
        CreateMigrationsTable: "create table if not exists schema_migrations (id text primary key, applied_at timestamptz not null default now())",
        InsertPackage: """
            insert into packages (ecosystem, name, normalized_name, account_id)
            values ($1, $2, $3, $4)
            on conflict (ecosystem, normalized_name) do nothing
            """,
        LockPackage: "select id from packages where ecosystem = $1 and normalized_name = $2 for update",
        InsertAccount: "insert into accounts (name, normalized_name, kind) values ($1, $2, $3) on conflict (normalized_name) do nothing returning id, created_at",
        InsertClaim: """
            insert into claims (account_id, ecosystem, pattern, normalized_pattern, is_prefix, protected_override)
            values ($1, $2, $3, $4, $5, $6) returning id, created_at
            """,
        DeleteTrustPolicy: "delete from trust_policies where account_id = $1 and name = $2 returning ecosystem, pattern",
        ListTrustPins: "select account_id, issuer, kind, path, id, pinned_at from trust_pins where account_id = any($1) and ($2::text is null or issuer = $2) order by issuer, kind, path",
        InsertTrustPin: "insert into trust_pins (account_id, issuer, kind, path, id) values ($1, $2, $3, $4, $5) on conflict do nothing",
        SetTrustPin: """
            insert into trust_pins (account_id, issuer, kind, path, id) values ($1, $2, $3, $4, $5)
            on conflict (account_id, issuer, kind, path) do update set id = excluded.id, pinned_at = clock_timestamp()
            where trust_pins.id <> excluded.id
            """,
        DeleteExpiredAssertions: "delete from used_assertions where expires_at < clock_timestamp() - interval '5 minutes'",
        InsertAssertion: "insert into used_assertions (issuer, jti, expires_at) values ($1, $2, $3) on conflict do nothing",
        ListAuditEvents: "select id, at, actor, action, target, details from audit_events where ($1::text is null or target = $1) order by id desc limit $2");

    /// <summary>Initializes a new instance of the <see cref="PostgresDatabase"/> class.</summary>
    /// <param name="connectionString">The connection string.</param>
    public PostgresDatabase(string connectionString)
        : base(DatabaseProvider.Postgres, CreateDataSource(connectionString), PostgresStatements)
    {
    }

    /// <inheritdoc/>
    public override bool IsTransient(DbException exception) => exception is NpgsqlException { IsTransient: true };

    /// <inheritdoc/>
    internal override async Task LockAsync(DbConnection connection, DbTransaction transaction, DatabaseLock name, CancellationToken cancellationToken)
    {
        await using var command = this.Command(connection, transaction, string.Create(CultureInfo.InvariantCulture, $"select pg_advisory_xact_lock({(long)name})"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    internal override string[]? ReadStrings(DbDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<string[]>(ordinal);

    /// <inheritdoc/>
    private protected override DbParameter Parameter(int number, object? value) => new NpgsqlParameter { Value = value ?? DBNull.Value };

    private static NpgsqlDataSource CreateDataSource(string connectionString)
    {
        var builder = new NpgsqlSlimDataSourceBuilder(connectionString);
        builder.EnableArrays();
        builder.EnableTransportSecurity(); // hosted databases require TLS; the slim builder leaves it out
        return builder.Build();
    }
}
