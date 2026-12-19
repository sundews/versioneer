// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PostgresVersionStoreSession.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NuGet.Versioning;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Leases;
using Versioneer.Domain.Versioning;

/// <summary>One transaction against <see cref="PostgresVersionStore"/>. Disposing it without committing rolls back.</summary>
internal sealed class PostgresVersionStoreSession : IVersionStoreSession
{
    private const string LeaseColumns =
        "id, package_id, fence, state, end_reason, hold_seconds, queued_at, acquired_at, renewed_at, expires_at, hold_until, ended_at, "
        + "holder_subject, holder_repository, run_identity, run_attempt, stage, commit_sha, base_set, base_version, base_commit, allocation_id, hotfix";

    private readonly NpgsqlConnection connection;
    private readonly NpgsqlTransaction transaction;

    public PostgresVersionStoreSession(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        this.connection = connection;
        this.transaction = transaction;
    }

    public async Task<PackageRecord> LockPackageAsync(PackageKey key, long? accountId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);

        // Concurrent first requests for a new package: the second insert waits on the unique index, then does nothing.
        // A new package takes the default scheme of the most specific claim that covers it (ADR 0010).
        await using (var insert = this.Command(
            """
            insert into packages (ecosystem, name, normalized_name, account_id, scheme)
            values ($1, $2, $3, $4, (
                select c.default_scheme from claims c
                where c.account_id = $4 and c.default_scheme is not null and c.ecosystem in ($1, '*')
                  and (c.normalized_pattern = lower($3) or (c.is_prefix and starts_with(lower($3), c.normalized_pattern)))
                order by c.is_prefix, length(c.normalized_pattern) desc
                limit 1))
            on conflict (ecosystem, normalized_name) do nothing
            """,
            key.Ecosystem,
            key.Name,
            key.NormalizedName,
            accountId))
        {
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return await this.SelectForUpdateAsync(key, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Package {key} was not created.");
    }

    public Task<PackageRecord?> LockExistingPackageAsync(PackageKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        return this.SelectForUpdateAsync(key, cancellationToken);
    }

    public async Task SetSchemeAsync(long packageId, VersioningScheme scheme, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        await using var command = this.Command("update packages set scheme = $2 where id = $1", packageId, scheme.Name);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> VersionExistsAsync(long packageId, NuGetVersion version, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(version);
        await using var command = this.Command(
            """
            select exists (select 1 from allocations where package_id = $1 and normalized_version = $2)
                or exists (select 1 from observations where package_id = $1 and normalized_version = $2)
            """,
            packageId,
            NormalizeVersion(version));
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    public async Task<DateTime> GetUtcNowAsync(CancellationToken cancellationToken)
    {
        await using var command = this.Command("select clock_timestamp()");
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return DateTime.SpecifyKind((DateTime)value!, DateTimeKind.Utc);
    }

    public async Task<AllocationRecord?> FindAllocationByRunAsync(long packageId, string runIdentity, CancellationToken cancellationToken)
    {
        await using var command = this.Command(
            "select line, full_version, stage, bump, actor, created_at, commit_sha, id from allocations where package_id = $1 and run_identity = $2",
            packageId,
            runIdentity);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new AllocationRecord(
            packageId,
            ParseLine(reader.GetString(0)),
            NuGetVersion.Parse(reader.GetString(1)),
            reader.GetString(2),
            Enum.Parse<Bump>(reader.GetString(3)),
            runIdentity,
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetDateTime(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetInt64(7));
    }

    public async Task<IReadOnlyCollection<NuGetVersion>> GetKnownVersionsAsync(long packageId, int major, int minor, CancellationToken cancellationToken)
    {
        await using var command = this.Command(
            """
            select full_version from allocations where package_id = $1 and major = $2 and minor = $3
            union all
            select full_version from observations where package_id = $1 and major = $2 and minor = $3
            """,
            packageId,
            major,
            minor);
        var versions = new List<NuGetVersion>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (NuGetVersion.TryParse(reader.GetString(0), out var version))
            {
                versions.Add(version);
            }
        }

        return versions;
    }

    /// <summary>
    /// Whether a stable version in the line is on one of the package's expected feeds, in any state (ADR 0017). Imports
    /// from git tags, files or other feeds don't count.
    /// </summary>
    public async Task<bool> IsStableVersionSeenAsync(long packageId, Line line, CancellationToken cancellationToken)
    {
        await using var command = this.Command(
            """
            select exists (
                select 1 from observations o
                join expected_feeds f on f.package_id = o.package_id and f.feed = o.feed
                where o.package_id = $1 and o.major = $2 and o.minor = $3 and ($4 < 0 or o.patch = $4) and not o.is_prerelease)
            """,
            packageId,
            line.Major,
            line.Minor,
            line.Patch ?? -1);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    public async Task<bool> IsAnyStableVersionSeenAsync(long packageId, CancellationToken cancellationToken)
    {
        await using var command = this.Command(
            """
            select exists (
                select 1 from observations o
                join expected_feeds f on f.package_id = o.package_id and f.feed = o.feed
                where o.package_id = $1 and not o.is_prerelease)
            """,
            packageId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    public async Task<int> CountStableAllocationsAsync(long packageId, Line line, DateTime since, CancellationToken cancellationToken)
    {
        await using var command = this.Command(
            "select count(*) from allocations where package_id = $1 and line = $2 and created_at >= $3",
            packageId,
            line.ToString(),
            since);
        return (int)(long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    public async Task<bool> HasStableAllocationAsync(long packageId, CancellationToken cancellationToken)
    {
        await using var command = this.Command("select exists (select 1 from allocations where package_id = $1)", packageId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    public async Task<IReadOnlyCollection<NuGetVersion>> GetAllocatedVersionsAsync(long packageId, int major, int minor, CancellationToken cancellationToken)
    {
        await using var command = this.Command("select full_version from allocations where package_id = $1 and major = $2 and minor = $3", packageId, major, minor);
        var versions = new List<NuGetVersion>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (NuGetVersion.TryParse(reader.GetString(0), out var version))
            {
                versions.Add(version);
            }
        }

        return versions;
    }

    /// <summary>
    /// Adds a stable allocation and, in the same transaction, a <c>check</c> job due 1 minute after it when the package
    /// has an expected feed for its stage (ADR 0017).
    /// </summary>
    public async Task<long> AddAllocationAsync(AllocationRecord allocation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(allocation);
        var version = allocation.Version;
        await using var command = this.Command(
            """
            with a as (
                insert into allocations (package_id, line, major, minor, patch, revision, normalized_version, full_version,
                                         stage, bump, run_identity, actor, created_at, commit_sha)
                values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)
                returning id, package_id, stage, created_at),
            j as (
                insert into jobs (kind, package_id, allocation_id, run_at)
                select 'check', a.package_id, a.id, a.created_at + interval '1 minute' from a
                where exists (
                    select 1 from expected_feeds f
                    where f.package_id = a.package_id and (f.stages is null or a.stage = any(f.stages))))
            select id from a
            """,
            allocation.PackageId,
            allocation.Line.ToString(),
            version.Major,
            version.Minor,
            version.Patch,
            version.Revision,
            NormalizeVersion(version),
            version.ToFullString(),
            allocation.Stage,
            allocation.Bump.ToString(),
            allocation.RunIdentity,
            allocation.Actor,
            allocation.CreatedAt,
            allocation.Commit);
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    public async Task UpdatePackageAsync(long packageId, Line? currentLine, LastBump? lastBump, DateTime? lastPrereleaseAt, CancellationToken cancellationToken)
    {
        await using var command = this.Command(
            """
            update packages
            set current_line = $2, last_bump_kind = $3, last_bump_line = $4, last_bump_at = $5, last_prerelease_at = $6
            where id = $1
            """,
            packageId,
            currentLine?.ToString(),
            lastBump?.Kind.ToString(),
            lastBump?.Line.ToString(),
            lastBump?.At,
            lastPrereleaseAt);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19, $20, $21, $22, $23)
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
                ended_at = $9, base_set = $10, base_version = $11, base_commit = $12, allocation_id = $13, hotfix = $14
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
            lease.EndedAt,
            lease.BaseSet,
            lease.BaseVersion,
            lease.BaseCommit,
            lease.AllocationId,
            lease.Hotfix);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task CommitAsync(CancellationToken cancellationToken) => this.transaction.CommitAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await this.transaction.DisposeAsync().ConfigureAwait(false);
        await this.connection.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>The key used for uniqueness: the normalized version, lower case (prerelease labels compare case-insensitively).</summary>
    /// <param name="version">The version.</param>
    /// <returns>The key.</returns>
    internal static string NormalizeVersion(NuGetVersion version) => version.ToNormalizedString().ToLowerInvariant();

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
        lease.BaseSet,
        lease.BaseVersion,
        lease.BaseCommit,
        lease.AllocationId,
        lease.Hotfix,
    ];

    private static async Task<IReadOnlyList<LeaseRecord>> ReadLeasesAsync(NpgsqlCommand command, CancellationToken cancellationToken)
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
                reader.GetDateTime(6),
                reader.IsDBNull(7) ? null : reader.GetDateTime(7),
                reader.GetDateTime(8),
                reader.GetDateTime(9),
                reader.IsDBNull(10) ? null : reader.GetDateTime(10),
                reader.IsDBNull(11) ? null : reader.GetDateTime(11),
                reader.GetString(12),
                reader.IsDBNull(13) ? null : reader.GetString(13),
                reader.IsDBNull(14) ? null : reader.GetString(14),
                reader.IsDBNull(15) ? null : reader.GetString(15),
                reader.GetString(16),
                reader.IsDBNull(17) ? null : reader.GetString(17),
                reader.GetBoolean(18),
                reader.IsDBNull(19) ? null : reader.GetString(19),
                reader.IsDBNull(20) ? null : reader.GetString(20),
                reader.IsDBNull(21) ? null : reader.GetInt64(21),
                reader.GetBoolean(22)));
        }

        return leases;
    }

    private static VersioningScheme ParseScheme(string value) =>
        VersioningScheme.TryParse(value, out var scheme, out _) ? scheme : throw new InvalidOperationException($"Invalid scheme '{value}' in the database.");

    private static Line ParseLine(string value) =>
        Line.TryParse(value, out var line) ? line : throw new InvalidOperationException($"Invalid line '{value}' in the database.");

    private async Task<PackageRecord?> SelectForUpdateAsync(PackageKey key, CancellationToken cancellationToken)
    {
        await using var select = this.Command(
            """
            select id, current_line, last_bump_kind, last_bump_line, last_bump_at, last_prerelease_at,
                   stable_allocations_per_hour, has_expected_feed, scheme, patch_step
            from packages where ecosystem = $1 and normalized_name = $2
            for update
            """,
            key.Ecosystem,
            key.NormalizedName);
        await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        LastBump? lastBump = null;
        if (!reader.IsDBNull(2))
        {
            lastBump = new LastBump(Enum.Parse<Bump>(reader.GetString(2)), ParseLine(reader.GetString(3)), reader.GetDateTime(4));
        }

        return new PackageRecord(
            reader.GetInt64(0),
            reader.IsDBNull(8) ? null : ParseScheme(reader.GetString(8)),
            reader.IsDBNull(1) ? null : ParseLine(reader.GetString(1)),
            lastBump,
            reader.IsDBNull(5) ? null : reader.GetDateTime(5),
            reader.GetInt32(6),
            reader.GetBoolean(7),
            reader.GetInt32(9));
    }

    private NpgsqlCommand Command(string sql, params object?[] parameters)
    {
        var command = new NpgsqlCommand(sql, this.connection, this.transaction);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = parameter ?? DBNull.Value });
        }

        return command;
    }
}
