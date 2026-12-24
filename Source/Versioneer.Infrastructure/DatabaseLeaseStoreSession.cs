// --------------------------------------------------------------------------------------------------------------------
// <copyright file="DatabaseLeaseStoreSession.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure;

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Leases;
using Versioneer.Infrastructure.Accounts;

/// <summary>One transaction against <see cref="DatabaseLeaseStore"/>. Disposing it without committing rolls back.</summary>
internal sealed class DatabaseLeaseStoreSession : ILeaseStoreSession
{
    private const string LeaseColumns =
        "id, package_id, fence, state, end_reason, hold_seconds, queued_at, acquired_at, renewed_at, expires_at, hold_until, ended_at, "
        + "holder_subject, holder_repository, run_identity, run_attempt, stage, commit_sha";

    private readonly VersioneerDatabase database;
    private readonly DbConnection connection;
    private readonly DbTransaction transaction;

    public DatabaseLeaseStoreSession(VersioneerDatabase database, DbConnection connection, DbTransaction transaction)
    {
        this.database = database;
        this.connection = connection;
        this.transaction = transaction;
    }

    public async Task<long> LockPackageAsync(PackageKey key, long? accountId, string actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);

        if (await this.LockExistingPackageAsync(key, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return existing;
        }

        // Concurrent first requests for a new package: the second insert waits for the first, then does nothing, so the
        // event is written once.
        await using (var insert = this.Command(
            this.database.Statements.InsertPackage,
            key.Ecosystem,
            key.Name,
            key.NormalizedName,
            accountId))
        {
            if (await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1)
            {
                await AuditLog.AppendAsync(this.database, this.connection, this.transaction, actor, "package.created", key.ToString(), null, cancellationToken).ConfigureAwait(false);
            }
        }

        return await this.LockExistingPackageAsync(key, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Package {key} was not created.");
    }

    public async Task<long?> LockExistingPackageAsync(PackageKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var select = this.Command(
            this.database.Statements.LockPackage,
            key.Ecosystem,
            key.NormalizedName);
        return (long?)await select.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<DateTime> GetUtcNowAsync(CancellationToken cancellationToken)
    {
        await using var command = this.Command($"select {this.database.Statements.Now}");
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return DateTime.SpecifyKind((DateTime)value!, DateTimeKind.Utc);
    }

    public async Task<IReadOnlyList<LeaseRecord>> GetLiveLeasesAsync(long packageId, CancellationToken cancellationToken)
    {
        await using var command = this.Command($"select {LeaseColumns} from leases where package_id = $1 and state <> 'ended' order by fence", packageId);
        return await ReadLeasesAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<LeaseRecord?> FindLeaseAsync(long packageId, Guid id, CancellationToken cancellationToken)
    {
        await using var command = this.Command($"select {LeaseColumns} from leases where package_id = $1 and id = $2", packageId, id);
        var leases = await ReadLeasesAsync(command, cancellationToken).ConfigureAwait(false);
        return leases.Count == 0 ? null : leases[0];
    }

    public async Task<long> GetLastLeaseFenceAsync(long packageId, CancellationToken cancellationToken)
    {
        await using var command = this.Command("select coalesce(max(fence), 0) from leases where package_id = $1", packageId);
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    public async Task AddLeaseAsync(LeaseRecord lease, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        await using var command = this.Command(
            $"""
            insert into leases ({LeaseColumns})
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18)
            """,
            LeaseValues(lease));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateLeaseAsync(LeaseRecord lease, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        await using var command = this.Command(
            """
            update leases
            set state = $3, end_reason = $4, acquired_at = $5, renewed_at = $6, expires_at = $7, hold_until = $8,
                ended_at = $9
            where id = $1 and package_id = $2
            """,
            lease.Id,
            lease.PackageId,
            lease.State.ToString().ToLowerInvariant(),
            lease.EndReason?.ToString().ToLowerInvariant(),
            lease.AcquiredAt,
            lease.RenewedAt,
            lease.ExpiresAt,
            lease.HoldUntil,
            lease.EndedAt);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteEndedLeasesAsync(long packageId, DateTime endedBefore, CancellationToken cancellationToken)
    {
        await using var command = this.Command(
            """
            delete from leases
            where package_id = $1 and state = 'ended' and ended_at < $2
                and fence < (select max(newest.fence) from leases newest where newest.package_id = $1)
            """,
            packageId,
            endedBefore);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task CommitAsync(CancellationToken cancellationToken) => this.transaction.CommitAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await this.transaction.DisposeAsync().ConfigureAwait(false);
        await this.connection.DisposeAsync().ConfigureAwait(false);
    }

    private static object?[] LeaseValues(LeaseRecord lease) =>
    [
        lease.Id,
        lease.PackageId,
        lease.Fence,
        lease.State.ToString().ToLowerInvariant(),
        lease.EndReason?.ToString().ToLowerInvariant(),
        lease.HoldSeconds,
        lease.QueuedAt,
        lease.AcquiredAt,
        lease.RenewedAt,
        lease.ExpiresAt,
        lease.HoldUntil,
        lease.EndedAt,
        lease.HolderSubject,
        lease.HolderRepository,
        lease.RunIdentity,
        lease.RunAttempt,
        lease.Stage,
        lease.Commit,
    ];

    private static async Task<IReadOnlyList<LeaseRecord>> ReadLeasesAsync(DbCommand command, CancellationToken cancellationToken)
    {
        var leases = new List<LeaseRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            leases.Add(new LeaseRecord(
                reader.GetGuid(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                Enum.Parse<LeaseState>(reader.GetString(3), true),
                reader.IsDBNull(4) ? null : Enum.Parse<LeaseEndReason>(reader.GetString(4), true),
                reader.GetInt32(5),
                reader.GetUtc(6),
                reader.GetUtcOrNull(7),
                reader.GetUtc(8),
                reader.GetUtc(9),
                reader.GetUtcOrNull(10),
                reader.GetUtcOrNull(11),
                reader.GetString(12),
                reader.GetStringOrNull(13),
                reader.GetStringOrNull(14),
                reader.GetStringOrNull(15),
                reader.GetString(16),
                reader.GetStringOrNull(17)));
        }

        return leases;
    }

    private DbCommand Command(string sql, params object?[] parameters) => this.database.Command(this.connection, this.transaction, sql, parameters);
}
