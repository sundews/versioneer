// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedWorker.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Feeds;

using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Versioneer.Infrastructure.Feeds;
using Versioneer.Infrastructure.Packages;

/// <summary>
/// The background worker (ADR 0017): every instance runs it, and the job queue keeps them apart. Each round schedules
/// the daily syncs (at most once an hour per instance), claims up to <see cref="BatchSize"/> due jobs with a
/// <see cref="Lease"/>, and runs them, each until a deadline <see cref="LeaseMargin"/> short of its lease. A job that
/// throws or reaches its deadline is retried with backoff (attempts² minutes, at most an hour); after
/// <see cref="JobStore.MaxAttempts"/> attempts it is dropped with an error logged, except a daily sync, which is kept
/// until its day is over so its key stays taken. Every write that finishes a job checks the job's lease (see
/// <see cref="JobStore.ClaimAsync"/>).
/// </summary>
internal sealed partial class FeedWorker : BackgroundService
{
    /// <summary>The most jobs claimed in one round.</summary>
    public const int BatchSize = 10;

    /// <summary>How long a claimed job is held before another instance may claim it again.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    /// <summary>How long before its lease runs out a job is stopped: it runs at most <see cref="Lease"/> less this.</summary>
    public static readonly TimeSpan LeaseMargin = TimeSpan.FromSeconds(30);

    /// <summary>How often one instance schedules the daily syncs; scheduling is idempotent, so more instances do no harm.</summary>
    public static readonly TimeSpan ScheduleInterval = TimeSpan.FromHours(1);

    private readonly JobStore jobs;
    private readonly PackageStore packages;
    private readonly FeedWatcher watcher;
    private readonly FeedWatcherSettings settings;
    private readonly ILogger logger;
    private long? lastScheduled;

    /// <summary>Initializes a new instance of the <see cref="FeedWorker"/> class.</summary>
    /// <param name="jobs">The job queue.</param>
    /// <param name="packages">The package store.</param>
    /// <param name="watcher">Runs checks and syncs.</param>
    /// <param name="settings">The watcher's settings.</param>
    /// <param name="logger">The logger.</param>
    public FeedWorker(JobStore jobs, PackageStore packages, FeedWatcher watcher, FeedWatcherSettings settings, ILogger<FeedWorker> logger)
    {
        this.jobs = jobs;
        this.packages = packages;
        this.watcher = watcher;
        this.settings = settings;
        this.logger = logger;
    }

    /// <summary>
    /// Runs one round now: schedules the daily syncs if this instance hasn't in the last hour, then claims up to
    /// <see cref="BatchSize"/> due jobs and runs them. Tests call it with the worker disabled, to drive it step by step.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many jobs were claimed.</returns>
    public async Task<int> RunDueJobsAsync(CancellationToken cancellationToken)
    {
        if (this.lastScheduled is not { } last || Stopwatch.GetElapsedTime(last) >= ScheduleInterval)
        {
            var scheduled = await this.jobs.ScheduleDailySyncsAsync(cancellationToken).ConfigureAwait(false);
            this.lastScheduled = Stopwatch.GetTimestamp();
            if (scheduled > 0)
            {
                LogScheduled(this.logger, scheduled);
            }
        }

        var claimed = await this.jobs.ClaimAsync(BatchSize, Lease, cancellationToken).ConfigureAwait(false);
        await Task.WhenAll(claimed.Select(x => this.RunAsync(x, cancellationToken))).ConfigureAwait(false);
        return claimed.Count;
    }

    /// <summary>Gets the UTC day of a daily sync's key, <c>sync:&lt;package&gt;:&lt;yyyy-MM-dd&gt;</c>.</summary>
    /// <param name="key">The job's key.</param>
    /// <returns>The day, or <c>null</c> when the job isn't a daily sync.</returns>
    internal static DateOnly? DailySyncDay(string? key)
    {
        if (key == null || !key.StartsWith("sync:", StringComparison.Ordinal))
        {
            return null;
        }

        var day = key[(key.LastIndexOf(':') + 1)..];
        return DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) ? value : null;
    }

    /// <summary>
    /// Runs a claimed job until it is done or its deadline (<see cref="Lease"/> less <see cref="LeaseMargin"/>, or
    /// <paramref name="deadline"/> in tests) is reached; a job that reaches it has failed and is retried. Stopping the
    /// server stops it without counting as a failure: its lease runs out and it is claimed again.
    /// </summary>
    /// <param name="job">The job, as claimed.</param>
    /// <param name="stoppingToken">Stops the server.</param>
    /// <param name="deadline">How long the job may run, or <c>null</c> for <see cref="Lease"/> less <see cref="LeaseMargin"/>.</param>
    /// <returns>A task.</returns>
    internal async Task RunAsync(Job job, CancellationToken stoppingToken, TimeSpan? deadline = null)
    {
        var limit = deadline ?? Lease - LeaseMargin;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(limit);
        string failure;
        try
        {
            await this.RunCoreAsync(job, timeout.Token).ConfigureAwait(false);
            return;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
        {
            failure = string.Create(CultureInfo.InvariantCulture, $"It didn't finish within {limit.TotalSeconds:0} seconds.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            failure = exception.Message;
        }

        // The job's own token may be cancelled by now; the finishing write only stops with the server.
        await this.FailAsync(job, failure, stoppingToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!this.settings.WorkerEnabled)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var claimed = 0;
            try
            {
                claimed = await this.RunDueJobsAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // E.g. the database can't be reached for a moment; claimed jobs are claimed again when their lease ends.
                LogRoundFailed(this.logger, exception);
            }

            if (claimed < BatchSize)
            {
                try
                {
                    await Task.Delay(this.settings.PollInterval, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Scheduled the daily sync of {Count} packages.")]
    private static partial void LogScheduled(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "A round of the feed worker failed; it tries again.")]
    private static partial void LogRoundFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The {Kind} job {Id} of package {PackageId} failed (attempt {Attempts}); it is retried in {Delay}: {Reason}")]
    private static partial void LogRetry(ILogger logger, string kind, long id, long packageId, int attempts, TimeSpan delay, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "The {Kind} job {Id} of package {PackageId} failed {Attempts} times and is dropped: {Reason}")]
    private static partial void LogDropped(ILogger logger, string kind, long id, long packageId, int attempts, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "The daily sync job {Id} of package {PackageId} failed {Attempts} times; it is kept until the day is over, then dropped: {Reason}")]
    private static partial void LogGaveUpForTheDay(ILogger logger, long id, long packageId, int attempts, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The {Kind} job {Id} of package {PackageId} was claimed again or removed while it ran; it is left as it is now.")]
    private static partial void LogLeaseLost(ILogger logger, string kind, long id, long packageId);

    private static DateTime NextDay(DateOnly day) => day.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

    private async Task RunCoreAsync(Job job, CancellationToken cancellationToken)
    {
        switch (job.Kind)
        {
            case JobKind.Check:
                var next = job.AllocationId is { } allocationId ? await this.watcher.CheckAsync(allocationId, cancellationToken).ConfigureAwait(false) : null;
                var applied = next is { } runAt
                    ? await this.jobs.RescheduleAsync(job, runAt, null, cancellationToken).ConfigureAwait(false)
                    : await this.jobs.CompleteAsync(job, cancellationToken).ConfigureAwait(false);
                this.Finished(job, applied);
                break;
            case JobKind.Sync:
                await this.SyncAsync(job, cancellationToken).ConfigureAwait(false);
                break;
            default:
                await this.FailAsync(job with { Attempts = JobStore.MaxAttempts }, $"'{job.Kind}' isn't a job kind.", cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private async Task SyncAsync(Job job, CancellationToken cancellationToken)
    {
        // A daily sync that ran, or that failed every attempt, is kept until its day is over, so that its key stays
        // taken and the day's scheduling doesn't add it again; it is then due at midnight, and dropped without running.
        var day = DailySyncDay(job.Key);
        if (day is { } keyDay && DateOnly.FromDateTime(job.RunAt.ToUniversalTime()) > keyDay)
        {
            this.Finished(job, await this.jobs.DropAsync(job, cancellationToken).ConfigureAwait(false));
            return;
        }

        // A package's import (JobStore.ImportKey) runs like any other sync, and is deleted when it succeeds.
        var package = await this.packages.FindAsync(job.PackageId, cancellationToken).ConfigureAwait(false);
        if (package != null)
        {
            var (result, failed) = await this.watcher.SyncCoreAsync(package, cancellationToken).ConfigureAwait(false);
            if (failed)
            {
                await this.FailAsync(job, string.Join(" ", result.Feeds.Select(x => x.Error).OfType<string>()), cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        var applied = day is { } done && package != null
            ? await this.jobs.RescheduleAsync(job, NextDay(done), null, cancellationToken).ConfigureAwait(false)
            : await this.jobs.CompleteAsync(job, cancellationToken).ConfigureAwait(false);
        this.Finished(job, applied);
    }

    private async Task FailAsync(Job job, string reason, CancellationToken cancellationToken)
    {
        bool applied;
        if (job.Attempts < JobStore.MaxAttempts)
        {
            var delay = JobStore.RetryDelay(job.Attempts);
            LogRetry(this.logger, job.Kind, job.Id, job.PackageId, job.Attempts, delay, reason);
            applied = await this.jobs.RetryAsync(job, delay, reason, cancellationToken).ConfigureAwait(false);
        }
        else if (DailySyncDay(job.Key) is { } day)
        {
            // Dropping it would free its key, and the next round's scheduling would add the day's sync again.
            LogGaveUpForTheDay(this.logger, job.Id, job.PackageId, job.Attempts, reason);
            applied = await this.jobs.RescheduleAsync(job, NextDay(day), reason, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            LogDropped(this.logger, job.Kind, job.Id, job.PackageId, job.Attempts, reason);
            applied = await this.jobs.DropAsync(job, cancellationToken).ConfigureAwait(false);
        }

        this.Finished(job, applied);
    }

    private void Finished(Job job, bool applied)
    {
        if (!applied)
        {
            LogLeaseLost(this.logger, job.Kind, job.Id, job.PackageId);
        }
    }
}
