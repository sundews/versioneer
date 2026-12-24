// --------------------------------------------------------------------------------------------------------------------
// <copyright file="SqlServerDatabase.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

/// <summary>
/// SQL Server and Azure SQL Database. "Insert unless it exists" locks the key's range while it looks
/// (<c>updlock, holdlock</c>), so two transactions can't both find nothing. Lists are JSON.
/// </summary>
internal sealed partial class SqlServerDatabase : VersioneerDatabase
{
    // LockAsync's own error: another instance holds the lock for long, e.g. for a migration.
    private const int LockTimeoutError = 50002;

    // The severity from which on an error ends the connection.
    private const byte FatalClass = 20;

    private static readonly SqlStatements SqlServerStatements = new(
        Now: "sysutcdatetime()",
        CreateMigrationsTable: "if object_id('schema_migrations') is null create table schema_migrations (id nvarchar(200) collate Latin1_General_100_BIN2 not null primary key, applied_at datetime2 not null default sysutcdatetime())",
        InsertPackage: """
            insert into packages (ecosystem, name, normalized_name, account_id)
            select $1, $2, $3, $4
            where not exists (select 1 from packages with (updlock, holdlock) where ecosystem = $1 and normalized_name = $3)
            """,
        LockPackage: "select id from packages with (updlock, rowlock) where ecosystem = $1 and normalized_name = $2",
        InsertAccount: """
            insert into accounts (name, normalized_name, kind)
            output inserted.id, inserted.created_at
            select $1, $2, $3
            where not exists (select 1 from accounts with (updlock, holdlock) where normalized_name = $2)
            """,
        InsertClaim: """
            insert into claims (account_id, ecosystem, pattern, normalized_pattern, is_prefix, protected_override)
            output inserted.id, inserted.created_at
            values ($1, $2, $3, $4, $5, $6)
            """,
        DeleteTrustPolicy: "delete from trust_policies output deleted.ecosystem, deleted.pattern where account_id = $1 and name = $2",
        ListTrustPins: """
            select account_id, issuer, kind, path, id, pinned_at from trust_pins
            where account_id in (select cast(value as bigint) from openjson($1)) and ($2 is null or issuer = $2)
            order by issuer, kind, path
            """,
        InsertTrustPin: """
            insert into trust_pins (account_id, issuer, kind, path, id)
            select $1, $2, $3, $4, $5
            where not exists (select 1 from trust_pins with (updlock, holdlock) where account_id = $1 and issuer = $2 and kind = $3 and path = $4)
            """,
        SetTrustPin: """
            update trust_pins with (updlock, holdlock) set id = $5, pinned_at = sysutcdatetime()
            where account_id = $1 and issuer = $2 and kind = $3 and path = $4 and id <> $5;
            if @@rowcount = 0
                insert into trust_pins (account_id, issuer, kind, path, id)
                select $1, $2, $3, $4, $5
                where not exists (select 1 from trust_pins with (updlock, holdlock) where account_id = $1 and issuer = $2 and kind = $3 and path = $4)
            """,
        DeleteExpiredAssertions: "delete from used_assertions where expires_at < dateadd(minute, -5, sysutcdatetime())",
        InsertAssertion: """
            insert into used_assertions (issuer, jti, expires_at)
            select $1, $2, $3
            where not exists (select 1 from used_assertions with (updlock, holdlock) where issuer = $1 and jti = $2)
            """,
        ListAuditEvents: "select top ($2) id, at, actor, action, target, details from audit_events where $1 is null or target = $1 order by id desc");

    // Errors that pass: Azure SQL waking up, moving or busy (40613, 40197, 40501, 49918-49920, 10928, 10929, 4221), a
    // server that isn't there yet or a broken connection (-2, 53, 64, 121, 233, 258, 1225, 10053, 10054, 10060, 10061,
    // 11001, 17142, 17143, 18401), a database that is recovering (4060, 921, 922, 927) and a deadlock (1205).
    private static readonly HashSet<int> TransientErrors =
    [
        40613, 40197, 40501, 49918, 49919, 49920, 10928, 10929, 4221,
        -2, 53, 64, 121, 233, 258, 1225, 10053, 10054, 10060, 10061, 11001, 17142, 17143, 18401,
        4060, 921, 922, 927,
        1205, LockTimeoutError,
    ];

    /// <summary>Initializes a new instance of the <see cref="SqlServerDatabase"/> class.</summary>
    /// <param name="connectionString">The connection string.</param>
    public SqlServerDatabase(string connectionString)
        : base(DatabaseProvider.SqlServer, SqlClientFactory.Instance.CreateDataSource(ConnectionString(connectionString)), SqlServerStatements)
    {
    }

    /// <inheritdoc/>
    public override bool IsTransient(DbException exception) =>
        exception is SqlException error && error.Errors.Cast<SqlError>().Any(x =>
            TransientErrors.Contains(x.Number)
            || (x.Class >= FatalClass && x.Number is (0 or -1))); // hung up during the handshake (Linux); an unknown host (Windows)

    /// <inheritdoc/>
    internal override async Task LockAsync(DbConnection connection, DbTransaction transaction, DatabaseLock name, CancellationToken cancellationToken)
    {
        await using var command = this.Command(
            connection,
            transaction,
            $$"""
            declare @result int;
            exec @result = sp_getapplock @Resource = $1, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 25000;
            if @result < 0 throw {{LockTimeoutError}}, 'The database lock could not be taken.', 1;
            """,
            "versioneer:" + name);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    internal override string[]? ReadStrings(DbDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        using var document = JsonDocument.Parse(reader.GetString(ordinal));
        return [.. document.RootElement.EnumerateArray().Select(x => x.GetString()!)];
    }

    /// <inheritdoc/>
    internal override string[] Batches(string sql) =>
        [.. BatchSeparator().Split(sql).Where(x => !string.IsNullOrWhiteSpace(x))];

    /// <inheritdoc/>
    private protected override string Text(string sql) => Placeholder().Replace(sql, "@p$1");

    /// <inheritdoc/>
    private protected override DbParameter Parameter(int number, object? value)
    {
        var parameter = new SqlParameter { ParameterName = $"@p{number}" };
        switch (value)
        {
            case DateTime time:
                parameter.SqlDbType = SqlDbType.DateTime2; // the default, datetime, rounds to 3 ms
                parameter.Value = time;
                break;
            case string[] texts:
                parameter.Value = Json(writer => Array.ForEach(texts, writer.WriteStringValue));
                break;
            case long[] numbers:
                parameter.Value = Json(writer => Array.ForEach(numbers, writer.WriteNumberValue));
                break;
            default:
                parameter.Value = value ?? DBNull.Value;
                break;
        }

        return parameter;
    }

    private static string ConnectionString(string connectionString)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (!builder.ShouldSerialize("Pool Blocking Period"))
        {
            // Otherwise the pool answers with the last error, without trying, for up to a minute after the server is back.
            builder.PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock;
        }

        return builder.ConnectionString;
    }

    private static string Json(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            write(writer);
            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    [GeneratedRegex(@"\$(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^go\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex BatchSeparator();
}
