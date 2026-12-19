// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedStore.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Feeds;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NuGet.Versioning;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Management;
using Versioneer.Infrastructure.Accounts;
using Versioneer.Infrastructure.Packages;

/// <summary>
/// Expected feeds, what the watcher observes on them, and the feed status of allocations (plan §4, ADR 0017). Changes
/// to a package's feeds and observations lock the package row, like allocations and imports do.
/// </summary>
public sealed class FeedStore
{
    /// <summary>The largest number of expected feeds of one package.</summary>
    public const int MaxExpectedFeeds = 20;

    private static readonly string[] FeedTypes = ["nuget-v3", "npm", "cargo-sparse", "pypi-simple", "maven", "oci"];
    private readonly NpgsqlDataSource dataSource;

    /// <summary>Initializes a new instance of the <see cref="FeedStore"/> class.</summary>
    /// <param name="dataSource">The data source.</param>
    public FeedStore(NpgsqlDataSource dataSource)
    {
        this.dataSource = dataSource;
    }

    /// <summary>
    /// Checks a package's list of expected feeds as the store would take it: at most <see cref="MaxExpectedFeeds"/>,
    /// known types, http(s) URLs without credentials, names and stages that aren't empty, no feed given twice. Lets a
    /// caller reject a list before it changes anything else, e.g. creates the package.
    /// </summary>
    /// <param name="feeds">The feeds.</param>
    /// <exception cref="ManagementException">A feed is invalid (<see cref="ManagementError.InvalidRequest"/>).</exception>
    public static void Validate(IReadOnlyList<ExpectedFeed> feeds)
    {
        ArgumentNullException.ThrowIfNull(feeds);
        if (feeds.Count > MaxExpectedFeeds)
        {
            throw new ManagementException(ManagementError.InvalidRequest, $"A package has at most {MaxExpectedFeeds} expected feeds.");
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var feed in feeds)
        {
            if (feed == null || !FeedTypes.Contains(feed.Type))
            {
                throw new ManagementException(ManagementError.InvalidRequest, $"'{feed?.Type}' isn't a feed type. Use one of {string.Join(", ", FeedTypes)}.");
            }

            if (!Uri.TryCreate(feed.Url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) || uri.UserInfo.Length > 0)
            {
                throw new ManagementException(ManagementError.InvalidRequest, $"'{feed.Url}' isn't an http(s) URL without credentials.");
            }

            if (feed.Name != null && string.IsNullOrWhiteSpace(feed.Name))
            {
                throw new ManagementException(ManagementError.InvalidRequest, "A feed's 'name' can't be empty; leave it out for the package's name.");
            }

            if (feed.Stages != null && (feed.Stages.Count == 0 || feed.Stages.Any(string.IsNullOrWhiteSpace)))
            {
                throw new ManagementException(ManagementError.InvalidRequest, "A feed's 'stages' must name stages; leave it out for every stage.");
            }

            if (!ids.Add(feed.Feed))
            {
                throw new ManagementException(ManagementError.InvalidRequest, $"The feed {feed.Feed} is given twice.");
            }
        }
    }

    /// <summary>Lists a package's expected feeds, in the order of their feed IDs.</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The feeds.</returns>
    public async Task<IReadOnlyList<ExpectedFeed>> ListExpectedAsync(long packageId, CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadExpectedAsync(connection, null, packageId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Replaces a package's expected feeds with a new list (<c>PUT …/feeds</c>), keeping
    /// <c>packages.has_expected_feed</c> in step, in one transaction. Audited as <c>package.feeds-set</c>. The store
    /// keeps the type, URL and name as given; canonicalizing them (ADR 0016) and checking the type fits the
    /// ecosystem is the caller's.
    /// </summary>
    /// <param name="key">The package.</param>
    /// <param name="feeds">The feeds; empty removes them all.</param>
    /// <param name="actor">Who asked.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The package's feeds now.</returns>
    /// <exception cref="ManagementException">The package doesn't exist, or a feed is invalid or given twice.</exception>
    public async Task<IReadOnlyList<ExpectedFeed>> SetExpectedAsync(PackageKey key, IReadOnlyList<ExpectedFeed> feeds, string actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(feeds);
        Validate(feeds);
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var packageId = await LockPackageAsync(connection, transaction, key, cancellationToken).ConfigureAwait(false)
            ?? throw new ManagementException(ManagementError.PackageNotFound, $"{key} doesn't exist.");

        await using (var delete = Sql.Command(
            connection,
            transaction,
            "delete from expected_feeds where package_id = $1 and not (feed = any($2))",
            packageId,
            feeds.Select(x => x.Feed).ToArray()))
        {
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await InsertAsync(connection, transaction, packageId, feeds, true, cancellationToken).ConfigureAwait(false);
        var result = await UpdateHasExpectedFeedAsync(connection, transaction, packageId, cancellationToken).ConfigureAwait(false);
        await AuditLog.AppendAsync(connection, transaction, actor, "package.feeds-set", key.ToString(), AuditLog.Details(("feeds", Describe(result))), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Gives a package its default expected feeds (ADR 0017), but only when it has none, and queues their import
    /// (<see cref="JobStore.ImportKey"/>) in the same transaction, so the next <c>next</c> or <c>record</c> reads them
    /// first. Audited as <c>package.feeds-set</c> when they are added.
    /// </summary>
    /// <param name="key">The package.</param>
    /// <param name="feeds">The default feeds, e.g. <see cref="ExpectedFeed.NuGetOrg"/>.</param>
    /// <param name="actor">Who caused it.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether they were added: <c>false</c> when the package already had expected feeds or there are none to add.</returns>
    /// <exception cref="ManagementException">The package doesn't exist, or a feed is invalid or given twice.</exception>
    public async Task<bool> AddDefaultExpectedAsync(PackageKey key, IReadOnlyList<ExpectedFeed> feeds, string actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(feeds);
        Validate(feeds);
        if (feeds.Count == 0)
        {
            return false;
        }

        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var packageId = await LockPackageAsync(connection, transaction, key, cancellationToken).ConfigureAwait(false)
            ?? throw new ManagementException(ManagementError.PackageNotFound, $"{key} doesn't exist.");
        if ((await ReadExpectedAsync(connection, transaction, packageId, cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            return false;
        }

        await AddDefaultsAsync(connection, transaction, key, packageId, feeds, actor, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Records what the watcher read on a feed, quietly (no audit event per run), with the same semantics as an import
    /// (<see cref="PackageStore.ImportAsync"/>): a known version takes the state and publish time it has now unless
    /// they aren't known (<c>null</c>), and keeps when it was first seen. Versions the ecosystem doesn't accept are
    /// skipped. Never moves the current line.
    /// </summary>
    /// <param name="packageId">The package.</param>
    /// <param name="ecosystem">Its ecosystem, which parses the versions.</param>
    /// <param name="feed">The feed ID (<see cref="ExpectedFeed.Feed"/>).</param>
    /// <param name="versions">The versions the feed has.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What was new.</returns>
    /// <exception cref="ManagementException">The package doesn't exist.</exception>
    public async Task<ObservationResult> RecordObservationsAsync(long packageId, IEcosystem ecosystem, string feed, IReadOnlyList<ImportedVersion> versions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ecosystem);
        ArgumentException.ThrowIfNullOrEmpty(feed);
        ArgumentNullException.ThrowIfNull(versions);
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var command = Sql.Command(connection, transaction, "select id from packages where id = $1 for update", packageId))
        {
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) == null)
            {
                throw new ManagementException(ManagementError.PackageNotFound, $"Package {packageId} doesn't exist.");
            }
        }

        var skipped = new List<SkippedVersion>();
        int added = 0, known = 0;
        foreach (var item in versions)
        {
            if (ObservationWriter.Check(item, ecosystem, out var version) is { } reason)
            {
                skipped.Add(new SkippedVersion(item.Version ?? string.Empty, reason));
                continue;
            }

            if (await ObservationWriter.UpsertAsync(connection, transaction, packageId, feed, version!, item.State, item.PublishedAt, item.Commit, cancellationToken).ConfigureAwait(false))
            {
                added++;
            }
            else
            {
                known++;
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ObservationResult(added, known, skipped);
    }

    /// <summary>Reads an allocation with its package, stage and when it was made, for a check.</summary>
    /// <param name="allocationId">The allocation's ID.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The allocation, or <c>null</c>.</returns>
    public async Task<FeedAllocation?> GetAllocationAsync(long allocationId, CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(
            connection,
            null,
            """
            select a.id, a.package_id, p.ecosystem, p.name, a.normalized_version, a.full_version, a.stage, a.feed_status,
                   a.created_at, a.feed_checked_at, a.feed_seen_at
            from allocations a join packages p on p.id = a.package_id
            where a.id = $1
            """,
            allocationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var fullVersion = reader.GetString(5);
        return new FeedAllocation(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetString(2),
            reader.GetString(3),
            NuGetVersion.TryParse(fullVersion, out var parsed) ? parsed.ToNormalizedString() : reader.GetString(4),
            fullVersion,
            reader.GetString(6),
            reader.GetString(7),
            reader.GetDateTime(8),
            reader.IsDBNull(9) ? null : reader.GetDateTime(9),
            reader.IsDBNull(10) ? null : reader.GetDateTime(10));
    }

    /// <summary>
    /// Sets an allocation's feed status after a check, and when the feeds were checked (database clock); <c>seen</c>
    /// also sets when it was first seen. A <c>seen</c> allocation stays seen: a version that was on a feed was
    /// published. <see cref="FeedStatus.Allocated"/> only records the check.
    /// </summary>
    /// <param name="allocationId">The allocation's ID.</param>
    /// <param name="status">The status (<see cref="FeedStatus"/>).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The allocation's status now, or <c>null</c> when it doesn't exist.</returns>
    public async Task<string?> SetFeedStatusAsync(long allocationId, string status, CancellationToken cancellationToken)
    {
        if (!FeedStatus.All.Contains(status))
        {
            throw new ArgumentException($"'{status}' isn't a feed status.", nameof(status));
        }

        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(
            connection,
            null,
            """
            update allocations
            set feed_status = case when feed_status = 'seen' then 'seen' else $2 end,
                feed_checked_at = now(),
                feed_seen_at = case when $2 = 'seen' then coalesce(feed_seen_at, now()) else feed_seen_at end
            where id = $1
            returning feed_status
            """,
            allocationId,
            status);
        return (string?)await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Marks a package's allocations <c>seen</c> whose version is now observed, in any state, on an expected feed for
    /// their stage: allocations still <c>allocated</c>, a <c>gap</c> or <c>unknown</c> (ADR 0017).
    /// </summary>
    /// <param name="packageId">The package.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many were marked.</returns>
    public async Task<int> MarkSeenAsync(long packageId, CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(
            connection,
            null,
            """
            update allocations a
            set feed_status = 'seen', feed_checked_at = now(), feed_seen_at = coalesce(a.feed_seen_at, now())
            where a.package_id = $1 and a.feed_status in ('allocated', 'gap', 'unknown')
              and exists (
                  select 1 from observations o
                  join expected_feeds f on f.package_id = o.package_id and f.feed = o.feed
                  where o.package_id = a.package_id and o.normalized_version = a.normalized_version
                    and (f.stages is null or a.stage = any(f.stages)))
            """,
            packageId);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds a new package's default expected feeds and queues their import (<see cref="JobStore.ImportKey"/>, due now),
    /// in the caller's transaction, which holds the package. Audited as <c>package.feeds-set</c>.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="transaction">The transaction.</param>
    /// <param name="key">The package.</param>
    /// <param name="packageId">The package's ID.</param>
    /// <param name="feeds">The default feeds, checked with <see cref="Validate"/>.</param>
    /// <param name="actor">Who caused it.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    internal static async Task AddDefaultsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PackageKey key,
        long packageId,
        IReadOnlyList<ExpectedFeed> feeds,
        string actor,
        CancellationToken cancellationToken)
    {
        await InsertAsync(connection, transaction, packageId, feeds, false, cancellationToken).ConfigureAwait(false);
        var result = await UpdateHasExpectedFeedAsync(connection, transaction, packageId, cancellationToken).ConfigureAwait(false);
        await AuditLog.AppendAsync(
            connection,
            transaction,
            actor,
            "package.feeds-set",
            key.ToString(),
            AuditLog.Details(("feeds", Describe(result)), ("default", "true")),
            cancellationToken).ConfigureAwait(false);
        await JobStore.EnqueueAsync(connection, transaction, JobKind.Sync, packageId, null, JobStore.ImportKey(packageId), null, cancellationToken).ConfigureAwait(false);
    }

    private static string Describe(IReadOnlyList<ExpectedFeed> feeds) =>
        string.Join(" ", feeds.Select(x => x.Stages == null ? x.Feed : $"{x.Feed}[{string.Join(",", x.Stages)}]"));

    private static async Task<long?> LockPackageAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PackageKey key, CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(
            connection,
            transaction,
            "select id from packages where ecosystem = $1 and normalized_name = $2 for update",
            key.Ecosystem,
            key.NormalizedName);
        return (long?)await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long packageId, IReadOnlyList<ExpectedFeed> feeds, bool replace, CancellationToken cancellationToken)
    {
        foreach (var feed in feeds)
        {
            await using var command = Sql.Command(
                connection,
                transaction,
                $"""
                insert into expected_feeds (package_id, type, url, name, feed, stages)
                values ($1, $2, $3, $4, $5, $6::text[])
                on conflict (package_id, feed) do {(replace ? "update set type = excluded.type, url = excluded.url, name = excluded.name, stages = excluded.stages" : "nothing")}
                """,
                packageId,
                feed.Type,
                feed.Url,
                feed.Name,
                feed.Feed,
                feed.Stages?.Distinct(StringComparer.Ordinal).ToArray());
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<IReadOnlyList<ExpectedFeed>> UpdateHasExpectedFeedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long packageId, CancellationToken cancellationToken)
    {
        var feeds = await ReadExpectedAsync(connection, transaction, packageId, cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(connection, transaction, "update packages set has_expected_feed = $2 where id = $1", packageId, feeds.Count > 0);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return feeds;
    }

    private static async Task<IReadOnlyList<ExpectedFeed>> ReadExpectedAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long packageId, CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(
            connection,
            transaction,
            "select type, url, name, stages from expected_feeds where package_id = $1 order by feed",
            packageId);
        var feeds = new List<ExpectedFeed>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            feeds.Add(new ExpectedFeed(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetFieldValue<string[]>(3)));
        }

        return feeds;
    }
}
