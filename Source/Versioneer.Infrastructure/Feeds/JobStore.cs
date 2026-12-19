// --------------------------------------------------------------------------------------------------------------------
// <copyright file="JobStore.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Feeds;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

/// <summary>
/// The job queue (ADR 0017, plan §12.1): a table that any number of server instances share. Due jobs are claimed with
/// <c>FOR UPDATE SKIP LOCKED</c> in one short statement that sets a lease, so each job runs on one instance and
/// nothing holds a database session or lock while a feed is read (PgBouncer-safe). Times come from the database clock.
/// </summary>
public sealed class JobStore
{
    /// <summary>How many times a job is tried before it is dropped.</summary>
    public const int MaxAttempts = 10;

    private const string Columns = "id, kind, package_id, allocation_id, key, run_at, attempts, locked_until, last_error, created_at";
    private readonly NpgsqlDataSource dataSource;

    /// <summary>Initializes a new instance of the <see cref="JobStore"/> class.</summary>
    /// <param name="dataSource">The data source.</param>
    public JobStore(NpgsqlDataSource dataSource)
    {
        this.dataSource = dataSource;
    }

    /// <summary>Gets how long to wait before retrying a job that failed: attempts² minutes, at most an hour (ADR 0017).</summary>
    /// <param name="attempts">How many times it has been tried.</param>
    /// <returns>The delay.</returns>
    public static TimeSpan RetryDelay(int attempts) => TimeSpan.FromMinutes(Math.Min(60, Math.Max(1, attempts) * (long)Math.Max(1, attempts)));

    /// <summary>Gets the unique key of a package's daily sync.</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="day">The UTC day.</param>
    /// <returns><c>sync:&lt;package&gt;:&lt;yyyy-MM-dd&gt;</c>.</returns>
    public static string DailySyncKey(long packageId, DateOnly day) =>
        string.Create(CultureInfo.InvariantCulture, $"sync:{packageId}:{day:yyyy-MM-dd}");

    /// <summary>
    /// Gets the unique key of a package's import (ADR 0017): a <see cref="JobKind.Sync"/> queued when the package is
    /// created with expected feeds, before any feed is read. While it exists, every <c>next</c> and <c>record</c> of
    /// the package runs the sync first; it is removed once a sync succeeds.
    /// </summary>
    /// <param name="packageId">The package.</param>
    /// <returns><c>import:&lt;package&gt;</c>.</returns>
    public static string ImportKey(long packageId) => string.Create(CultureInfo.InvariantCulture, $"import:{packageId}");

    /// <summary>Adds a job.</summary>
    /// <param name="kind">The kind (<see cref="JobKind"/>).</param>
    /// <param name="packageId">The package.</param>
    /// <param name="allocationId">The allocation, for a check; else <c>null</c>.</param>
    /// <param name="key">A unique key for a scheduled job, or <c>null</c>; a job with the same key makes this do nothing.</param>
    /// <param name="runAt">When it is due, or <c>null</c> for now (database clock).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The new job's ID, or <c>null</c> when a job with the key exists.</returns>
    public async Task<long?> EnqueueAsync(string kind, long packageId, long? allocationId, string? key, DateTime? runAt, CancellationToken cancellationToken)
    {
        CheckKind(kind);
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await EnqueueAsync(connection, null, kind, packageId, allocationId, key, runAt, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Claims due jobs: those whose <c>run_at</c> has come and that no instance holds a lease on. Sets the lease
    /// (<c>locked_until</c> = now + <paramref name="lease"/>) and counts the attempt, in one short transaction. A job
    /// whose lease runs out (its instance died) is due again. Each job comes with the <c>locked_until</c> its claim
    /// set, which the finishing writes (<see cref="CompleteAsync"/>, <see cref="DropAsync"/>,
    /// <see cref="RescheduleAsync"/>, <see cref="RetryAsync"/>) check, so an instance whose lease ran out can't
    /// overwrite the work of the instance that claimed the job after it.
    /// </summary>
    /// <param name="limit">The most jobs to claim.</param>
    /// <param name="lease">How long the jobs are held.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The claimed jobs, the earliest due first.</returns>
    public async Task<IReadOnlyList<Job>> ClaimAsync(int limit, TimeSpan lease, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(
            connection,
            null,
            """
            with due as (
                select id from jobs
                where run_at <= now() and (locked_until is null or locked_until <= now())
                order by run_at, id
                limit $1
                for update skip locked)
            update jobs j
            set locked_until = now() + make_interval(secs => $2), attempts = j.attempts + 1
            from due where j.id = due.id
            returning j.id, j.kind, j.package_id, j.allocation_id, j.key, j.run_at, j.attempts, j.locked_until, j.last_error, j.created_at
            """,
            limit,
            lease.TotalSeconds);
        var jobs = await ReadAsync(command, cancellationToken).ConfigureAwait(false);
        return [.. jobs.OrderBy(x => x.RunAt).ThenBy(x => x.Id)];
    }

    /// <summary>
    /// Removes a job that is done, if the caller still holds its lease: the row still has the <c>locked_until</c> the
    /// claim set (<see cref="Job.LockedUntil"/>). A job whose lease ran out and that another instance claimed again is
    /// left to that instance.
    /// </summary>
    /// <param name="job">The job, as claimed.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether it was removed; <c>false</c> when the lease was lost or the job is gone.</returns>
    public Task<bool> CompleteAsync(Job job, CancellationToken cancellationToken) => this.DeleteAsync(job, cancellationToken);

    /// <summary>
    /// Removes a job that is given up on, e.g. after <see cref="MaxAttempts"/>, if the caller still holds its lease;
    /// the caller logs why.
    /// </summary>
    /// <param name="job">The job, as claimed.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether it was removed; <c>false</c> when the lease was lost or the job is gone.</returns>
    public Task<bool> DropAsync(Job job, CancellationToken cancellationToken) => this.DeleteAsync(job, cancellationToken);

    /// <summary>
    /// Makes a job due again at a given time and releases its lease, if the caller still holds it. Without an error it
    /// is the job's next planned run (a check's next step), which starts its attempts again; with one it is a retry,
    /// which keeps them.
    /// </summary>
    /// <param name="job">The job, as claimed.</param>
    /// <param name="runAt">When it is due.</param>
    /// <param name="lastError">Why it failed, or <c>null</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether it was changed; <c>false</c> when the lease was lost or the job is gone.</returns>
    public async Task<bool> RescheduleAsync(Job job, DateTime runAt, string? lastError, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(
            connection,
            null,
            """
            update jobs
            set run_at = $3, last_error = $4::text, locked_until = null, attempts = case when $4::text is null then 0 else attempts end
            where id = $1 and locked_until is not distinct from $2::timestamptz
            """,
            job.Id,
            Lease(job),
            ObservationWriter.ToUtc(runAt),
            lastError);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <summary>
    /// Makes a job that failed due again after a delay from now (database clock), keeping its attempts, and releases
    /// its lease, if the caller still holds it.
    /// </summary>
    /// <param name="job">The job, as claimed.</param>
    /// <param name="delay">The delay, e.g. <see cref="RetryDelay"/>.</param>
    /// <param name="lastError">Why it failed.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether it was changed; <c>false</c> when the lease was lost or the job is gone.</returns>
    public async Task<bool> RetryAsync(Job job, TimeSpan delay, string lastError, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(lastError);
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(
            connection,
            null,
            """
            update jobs set run_at = now() + make_interval(secs => $3), last_error = $4, locked_until = null
            where id = $1 and locked_until is not distinct from $2::timestamptz
            """,
            job.Id,
            Lease(job),
            delay.TotalSeconds,
            lastError);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <summary>Finds the job with a key, e.g. a package's import (<see cref="ImportKey"/>).</summary>
    /// <param name="key">The key.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The job, or <c>null</c>.</returns>
    public async Task<Job?> FindByKeyAsync(string key, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(connection, null, $"select {Columns} from jobs where key = $1", key);
        return (await ReadAsync(command, cancellationToken).ConfigureAwait(false)) is [var job] ? job : null;
    }

    /// <summary>
    /// Removes the job with a key, whoever holds it: e.g. a package's import that a request ran itself. An instance
    /// that holds its lease then finds it gone when it finishes, which does no harm.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether a job was removed.</returns>
    public async Task<bool> DeleteByKeyAsync(string key, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(connection, null, "delete from jobs where key = $1", key);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <summary>
    /// Schedules today's sync (UTC, database clock) of every package with expected feeds, keyed
    /// <c>sync:&lt;package&gt;:&lt;date&gt;</c> so that no instance schedules one twice, due at a time spread over the
    /// day by package. A time already past is due at once. Idempotent.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many syncs were scheduled.</returns>
    public async Task<int> ScheduleDailySyncsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(
            connection,
            null,
            """
            insert into jobs (kind, package_id, key, run_at)
            select 'sync', p.id, 'sync:' || p.id || ':' || to_char(d.day, 'YYYY-MM-DD'),
                   (d.day + make_interval(secs => (p.id * 7919) % 86400)) at time zone 'UTC'
            from packages p
            cross join (select (now() at time zone 'UTC')::date as day) d
            where exists (select 1 from expected_feeds f where f.package_id = p.id)
            on conflict (key) do nothing
            """);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists a package's jobs, the earliest due first.</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The jobs.</returns>
    public async Task<IReadOnlyList<Job>> ListAsync(long packageId, CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(connection, null, $"select {Columns} from jobs where package_id = $1 order by run_at, id", packageId);
        return await ReadAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds a job on a connection, in a transaction when one is given (e.g. with the package it is for).</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="transaction">The transaction, or <c>null</c>.</param>
    /// <param name="kind">The kind (<see cref="JobKind"/>).</param>
    /// <param name="packageId">The package.</param>
    /// <param name="allocationId">The allocation, for a check; else <c>null</c>.</param>
    /// <param name="key">A unique key, or <c>null</c>; a job with the same key makes this do nothing.</param>
    /// <param name="runAt">When it is due, or <c>null</c> for now (database clock).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The new job's ID, or <c>null</c> when a job with the key exists.</returns>
    internal static async Task<long?> EnqueueAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string kind,
        long packageId,
        long? allocationId,
        string? key,
        DateTime? runAt,
        CancellationToken cancellationToken)
    {
        CheckKind(kind);
        await using var command = Sql.Command(
            connection,
            transaction,
            """
            insert into jobs (kind, package_id, allocation_id, key, run_at)
            values ($1, $2, $3, $4, coalesce($5::timestamptz, now()))
            on conflict (key) do nothing
            returning id
            """,
            kind,
            packageId,
            allocationId,
            key,
            runAt is { } value ? ObservationWriter.ToUtc(value) : null);
        return (long?)await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void CheckKind(string kind)
    {
        if (kind is not (JobKind.Check or JobKind.Sync))
        {
            throw new ArgumentException($"'{kind}' isn't a job kind.", nameof(kind));
        }
    }

    private static async Task<IReadOnlyList<Job>> ReadAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var jobs = new List<Job>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            jobs.Add(new Job(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetDateTime(5),
                reader.GetInt32(6),
                reader.IsDBNull(7) ? null : reader.GetDateTime(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetDateTime(9)));
        }

        return jobs;
    }

    private static DateTime? Lease(Job job) => job.LockedUntil is { } lockedUntil ? ObservationWriter.ToUtc(lockedUntil) : null;

    private async Task<bool> DeleteAsync(Job job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(
            connection,
            null,
            "delete from jobs where id = $1 and locked_until is not distinct from $2::timestamptz",
            job.Id,
            Lease(job));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }
}

/// <summary>A job in the queue.</summary>
/// <param name="Id">The ID.</param>
/// <param name="Kind">The kind (<see cref="JobKind"/>).</param>
/// <param name="PackageId">The package.</param>
/// <param name="AllocationId">The allocation, for a check.</param>
/// <param name="Key">The unique key of a scheduled job, or <c>null</c>.</param>
/// <param name="RunAt">When it is due.</param>
/// <param name="Attempts">How many times it was claimed, this time included.</param>
/// <param name="LockedUntil">
/// When the lease runs out, or <c>null</c>. For a claimed job, the lease its claim set, which the finishing writes check.
/// </param>
/// <param name="LastError">Why it last failed, or <c>null</c>.</param>
/// <param name="CreatedAt">When it was added.</param>
public sealed record Job(
    long Id,
    string Kind,
    long PackageId,
    long? AllocationId,
    string? Key,
    DateTime RunAt,
    int Attempts,
    DateTime? LockedUntil,
    string? LastError,
    DateTime CreatedAt);
