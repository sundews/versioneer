// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedWatcher.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Feeds;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Npgsql;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Management;
using Versioneer.Feeds;
using Versioneer.Infrastructure.Feeds;
using Versioneer.Infrastructure.Packages;

/// <summary>
/// Watches the feeds a package's versions are expected on (ADR 0017): the check after an allocation, the sync of a
/// package's expected feeds, and the import when a package is created by its first <c>next</c> or <c>record</c>.
/// Feeds are read through the <see cref="FeedFetcher"/>'s guard; nothing holds a database session while one is read.
/// </summary>
internal sealed partial class FeedWatcher
{
    /// <summary>
    /// When an allocation's feeds are checked again after the first check (due 1 minute after it): 5 and 15 minutes,
    /// 1, 6 and 24 hours after the allocation. After the 24-hour check it is a gap or unknown.
    /// </summary>
    public static readonly IReadOnlyList<TimeSpan> CheckTimes =
        [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(6), TimeSpan.FromHours(24)];

    private readonly FeedStore feeds;
    private readonly JobStore jobs;
    private readonly PackageStore packages;
    private readonly FeedFetcher fetcher;
    private readonly FeedSettings fetchSettings;
    private readonly FeedWatcherSettings settings;
    private readonly EcosystemRegistry ecosystems;
    private readonly NpgsqlDataSource dataSource;
    private readonly ILogger logger;

    /// <summary>Initializes a new instance of the <see cref="FeedWatcher"/> class.</summary>
    /// <param name="feeds">The feed store.</param>
    /// <param name="jobs">The job queue.</param>
    /// <param name="packages">The package store.</param>
    /// <param name="fetcher">Reads feeds through the guard.</param>
    /// <param name="fetchSettings">The fetch settings, for the timeout of the import at creation.</param>
    /// <param name="settings">The watcher's settings.</param>
    /// <param name="ecosystems">The ecosystems, which parse versions.</param>
    /// <param name="dataSource">The data source, for the database clock.</param>
    /// <param name="logger">The logger.</param>
    public FeedWatcher(
        FeedStore feeds,
        JobStore jobs,
        PackageStore packages,
        FeedFetcher fetcher,
        FeedSettings fetchSettings,
        FeedWatcherSettings settings,
        EcosystemRegistry ecosystems,
        NpgsqlDataSource dataSource,
        ILogger<FeedWatcher> logger)
    {
        this.feeds = feeds;
        this.jobs = jobs;
        this.packages = packages;
        this.fetcher = fetcher;
        this.fetchSettings = fetchSettings;
        this.settings = settings;
        this.ecosystems = ecosystems;
        this.dataSource = dataSource;
        this.logger = logger;
    }

    /// <summary>
    /// Gets the expected feeds a new package of an ecosystem gets (ADR 0017): for <c>nuget</c>, nuget.org (or
    /// <c>Versioneer:Feeds:DefaultNuGetFeedUrl</c>) when <c>Versioneer:Feeds:DefaultExpectedFeeds</c> is on and the
    /// guard may fetch it; none for other ecosystems.
    /// </summary>
    /// <param name="ecosystem">The ecosystem.</param>
    /// <returns>The feeds; empty when there are none.</returns>
    public IReadOnlyList<ExpectedFeed> DefaultFeeds(string ecosystem)
    {
        var nuget = ExpectedFeed.NuGetOrg.Type;
        if (!this.settings.DefaultExpectedFeeds || !FeedSources.Fits(nuget, ecosystem) || !this.fetcher.MayFetch(new Uri(this.settings.DefaultNuGetFeedUrl)))
        {
            return [];
        }

        return [new ExpectedFeed(nuget, this.settings.DefaultNuGetFeedUrl)];
    }

    /// <summary>
    /// Reads every expected feed of a package, records what they have (new versions and changed states, quietly) and
    /// marks the allocations now on a feed for their stage <c>seen</c>, a gap included. Never moves the current line.
    /// </summary>
    /// <param name="package">The package.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What each feed had, and how many allocations were newly seen.</returns>
    public async Task<FeedSyncResult> SyncAsync(PackageInfo package, CancellationToken cancellationToken) =>
        (await this.SyncCoreAsync(package, cancellationToken).ConfigureAwait(false)).Result;

    /// <summary>Syncs a package, also saying whether a feed failed for now (unreachable, timed out), so a job can try again.</summary>
    /// <param name="package">The package.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The result, and whether a feed failed for now.</returns>
    public async Task<(FeedSyncResult Result, bool Failed)> SyncCoreAsync(PackageInfo package, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(package);
        var ecosystem = this.Ecosystem(package.Ecosystem);
        var expected = await this.feeds.ListExpectedAsync(package.Id, cancellationToken).ConfigureAwait(false);
        var entries = new List<FeedSyncEntry>();
        var failed = false;
        foreach (var feed in expected)
        {
            var (outcome, entry) = await this.ReadFeedAsync(package.Id, package.Name, ecosystem, feed, cancellationToken).ConfigureAwait(false);
            failed |= outcome == FeedReadOutcome.Failed;
            entries.Add(entry);
            if (entry.Error != null)
            {
                LogFeedUnreadable(this.logger, package.Ecosystem, package.Name, entry.Error);
            }
        }

        var seen = await this.feeds.MarkSeenAsync(package.Id, cancellationToken).ConfigureAwait(false);
        return (new FeedSyncResult(entries, seen), failed);
    }

    /// <summary>
    /// Checks an allocation's feeds (ADR 0017): reads the expected feeds for its stage, records what they have, and
    /// marks it <c>seen</c> as soon as one has it. Otherwise it is due again at the next of <see cref="CheckTimes"/>;
    /// after the last, it is a <c>gap</c> if a feed could be read during its checks, else <c>unknown</c>. When every
    /// feed can never be read (refused by the guard, or wanting credentials), it is <c>unknown</c> at once.
    /// </summary>
    /// <param name="allocationId">The allocation.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>When to check again, or <c>null</c> when the checks are over.</returns>
    public async Task<DateTime?> CheckAsync(long allocationId, CancellationToken cancellationToken)
    {
        var allocation = await this.feeds.GetAllocationAsync(allocationId, cancellationToken).ConfigureAwait(false);
        if (allocation == null || allocation.Status != FeedStatus.Allocated)
        {
            // Gone, or already decided (a sync saw it first).
            return null;
        }

        var expected = (await this.feeds.ListExpectedAsync(allocation.PackageId, cancellationToken).ConfigureAwait(false))
            .Where(x => x.AppliesTo(allocation.Stage))
            .ToList();
        if (expected.Count == 0)
        {
            // Its feeds were removed since: nothing to check.
            return null;
        }

        var ecosystem = this.Ecosystem(allocation.Ecosystem);
        var outcomes = new List<FeedReadOutcome>();
        foreach (var feed in expected)
        {
            var (outcome, entry) = await this.ReadFeedAsync(allocation.PackageId, allocation.PackageName, ecosystem, feed, cancellationToken).ConfigureAwait(false);
            outcomes.Add(outcome);
            if (entry.Error != null)
            {
                LogFeedUnreadable(this.logger, allocation.Ecosystem, allocation.PackageName, entry.Error);
            }
        }

        await this.feeds.MarkSeenAsync(allocation.PackageId, cancellationToken).ConfigureAwait(false);
        var now = await this.feeds.GetAllocationAsync(allocationId, cancellationToken).ConfigureAwait(false);
        if (now == null || now.Status != FeedStatus.Allocated)
        {
            return null;
        }

        if (outcomes.All(x => x == FeedReadOutcome.Refused))
        {
            await this.feeds.SetFeedStatusAsync(allocationId, FeedStatus.Unknown, cancellationToken).ConfigureAwait(false);
            return null;
        }

        // feed_checked_at records that a feed could be read during the checks; the last check decides gap or unknown by it.
        var read = outcomes.Any(x => x is FeedReadOutcome.Read or FeedReadOutcome.NotFound);
        if (read)
        {
            await this.feeds.SetFeedStatusAsync(allocationId, FeedStatus.Allocated, cancellationToken).ConfigureAwait(false);
        }

        var clock = await this.UtcNowAsync(cancellationToken).ConfigureAwait(false);
        foreach (var after in CheckTimes)
        {
            if (allocation.CreatedAt + after > clock)
            {
                return allocation.CreatedAt + after;
            }
        }

        var status = read || allocation.FeedCheckedAt != null ? FeedStatus.Gap : FeedStatus.Unknown;
        await this.feeds.SetFeedStatusAsync(allocationId, status, cancellationToken).ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// Imports a package's versions before a <c>next</c> or <c>record</c> allocates (ADR 0017). A package that doesn't
    /// exist and whose ecosystem has a default feed is created (its claim's default scheme, the caller's account) with
    /// that feed and, in the same transaction, its import job (<see cref="JobStore.ImportKey"/>). While a package has
    /// that job, every request runs the sync first, so no version can be one the registry already has, whichever
    /// request comes first. Several requests may run it at once; its writes are idempotent. It runs within the feed
    /// timeout on its own deadline, not the request's, so a client that disconnects doesn't stop it half way. Once a
    /// sync succeeds the job is deleted; one that fails or takes too long is logged and left to the worker or the next
    /// request, and the allocation goes ahead.
    /// </summary>
    /// <param name="key">The package.</param>
    /// <param name="accountId">The account the caller acts for.</param>
    /// <param name="actor">Who asked.</param>
    /// <param name="cancellationToken">The request's cancellation token, for the database reads before the sync.</param>
    /// <returns>A task.</returns>
    public async Task ImportBeforeAllocatingAsync(PackageKey key, long? accountId, string actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var package = await this.packages.FindAsync(key, cancellationToken).ConfigureAwait(false);
        if (package == null)
        {
            var defaults = this.DefaultFeeds(key.Ecosystem);
            if (defaults.Count == 0)
            {
                return;
            }

            try
            {
                package = await this.packages.CreateAsync(key, accountId, null, false, defaults, actor, cancellationToken).ConfigureAwait(false);
            }
            catch (ManagementException exception) when (exception.Error == ManagementError.PackageExists)
            {
                // Another request created it a moment ago, with its import job if it has one.
                package = await this.packages.FindAsync(key, cancellationToken).ConfigureAwait(false);
                if (package == null)
                {
                    return;
                }
            }
        }

        var importKey = JobStore.ImportKey(package.Id);
        if (await this.jobs.FindByKeyAsync(importKey, cancellationToken).ConfigureAwait(false) == null)
        {
            return;
        }

        // Not linked to the request: a client that goes away mustn't stop the sync half way, but it never outlives the timeout.
        using var timeout = new CancellationTokenSource(this.fetchSettings.Timeout);
        string? failure;
        try
        {
            var (result, failed) = await this.SyncCoreAsync(package, timeout.Token).ConfigureAwait(false);
            failure = failed ? string.Join(" ", result.Feeds.Select(x => x.Error).OfType<string>()) : null;
            if (failure == null)
            {
                await this.jobs.DeleteByKeyAsync(importKey, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            failure = string.Create(CultureInfo.InvariantCulture, $"The feeds weren't read within {this.fetchSettings.Timeout.TotalSeconds:0} seconds.");
        }

        if (failure != null)
        {
            LogImportFailed(this.logger, key.Ecosystem, key.Name, failure);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A feed of {Ecosystem}/{Name} can't be read: {Reason}")]
    private static partial void LogFeedUnreadable(ILogger logger, string ecosystem, string name, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The feeds of {Ecosystem}/{Name} couldn't be imported before allocating; its import job stays queued. {Reason}")]
    private static partial void LogImportFailed(ILogger logger, string ecosystem, string name, string reason);

    private IEcosystem Ecosystem(string name) =>
        this.ecosystems.TryGet(name, out var ecosystem) ? ecosystem : throw new InvalidOperationException($"The ecosystem '{name}' of a package isn't known.");

    private async Task<(FeedReadOutcome Outcome, FeedSyncEntry Entry)> ReadFeedAsync(
        long packageId,
        string packageName,
        IEcosystem ecosystem,
        ExpectedFeed feed,
        CancellationToken cancellationToken)
    {
        if (FeedSources.Find(feed.Type) is not { } source)
        {
            return (FeedReadOutcome.Refused, new FeedSyncEntry(feed.Feed, false, 0, 0, $"{feed.Type} feeds can't be read yet."));
        }

        var read = await this.fetcher.ReadAsync(source, new ImportSource(feed.Type, feed.Url, feed.Name), packageName, cancellationToken).ConfigureAwait(false);
        if (read.Outcome != FeedReadOutcome.Read)
        {
            return (read.Outcome, new FeedSyncEntry(feed.Feed, false, 0, 0, read.Error));
        }

        var recorded = await this.feeds.RecordObservationsAsync(packageId, ecosystem, feed.Feed, read.Versions, cancellationToken).ConfigureAwait(false);
        return (FeedReadOutcome.Read, new FeedSyncEntry(feed.Feed, true, read.Versions.Count, recorded.New, null));
    }

    private async Task<DateTime> UtcNowAsync(CancellationToken cancellationToken)
    {
        await using var command = this.dataSource.CreateCommand("select clock_timestamp()");
        return DateTime.SpecifyKind((DateTime)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!, DateTimeKind.Utc);
    }
}

/// <summary>What a sync of a package's expected feeds found (<c>POST …/feeds:sync</c>).</summary>
/// <param name="Feeds">Each expected feed.</param>
/// <param name="Seen">How many allocations were newly marked <c>seen</c>.</param>
internal sealed record FeedSyncResult(IReadOnlyList<FeedSyncEntry> Feeds, int Seen);

/// <summary>What one feed had.</summary>
/// <param name="Feed">The feed ID, <c>type:url[#name]</c>.</param>
/// <param name="Found">Whether the feed was read and has the package.</param>
/// <param name="Versions">How many versions the feed has.</param>
/// <param name="Imported">How many of them were new to Versioneer.</param>
/// <param name="Error">Why the feed couldn't be read, or <c>null</c> when it was.</param>
internal sealed record FeedSyncEntry(string Feed, bool Found, int Versions, int Imported, string? Error);
