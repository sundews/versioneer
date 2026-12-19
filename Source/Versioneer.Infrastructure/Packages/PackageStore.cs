// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PackageStore.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Packages;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NuGet.Versioning;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Management;
using Versioneer.Domain.Versioning;
using Versioneer.Infrastructure.Accounts;
using Versioneer.Infrastructure.Feeds;

/// <summary>
/// Package settings, the manual line, version lookups and imports (plan §9). Changes lock the package row, like
/// allocations do, so they never interleave with a <c>next</c> for the same package.
/// </summary>
public sealed class PackageStore
{
    /// <summary>The largest number of versions in one import request.</summary>
    public const int MaxImportSize = 5000;

    /// <summary>
    /// The columns of a <see cref="VersionEntry"/> from <c>allocations a</c>, up to whether it is seen: on an expected
    /// feed (<c>feed_seen_at</c>, or observed on one); for a package without expected feeds, observed on any feed or
    /// import. With expected feeds, an import from git tags or another feed doesn't make a version seen: a tag can exist
    /// for a version whose push failed (ADR 0017, ADR 0021).
    /// </summary>
    private const string AllocationColumns =
        """
        select a.id, a.normalized_version, a.full_version, a.line, a.stage, a.bump, a.feed_status, a.actor, a.created_at,
               a.feed_seen_at is not null or exists (
                   select 1 from observations s
                   where s.package_id = a.package_id and s.normalized_version = a.normalized_version
                     and (exists (select 1 from expected_feeds f where f.package_id = s.package_id and f.feed = s.feed)
                          or not exists (select 1 from expected_feeds f where f.package_id = s.package_id)))
        """;

    private readonly NpgsqlDataSource dataSource;

    /// <summary>Initializes a new instance of the <see cref="PackageStore"/> class.</summary>
    /// <param name="dataSource">The data source.</param>
    public PackageStore(NpgsqlDataSource dataSource)
    {
        this.dataSource = dataSource;
    }

    /// <summary>Finds a package.</summary>
    /// <param name="key">The package.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The package, or <c>null</c>.</returns>
    public async Task<PackageInfo?> FindAsync(PackageKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadAsync(connection, null, key, false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Finds a package by its ID, e.g. for a job.</summary>
    /// <param name="packageId">The package's ID.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The package, or <c>null</c>.</returns>
    public async Task<PackageInfo?> FindAsync(long packageId, CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadAsync(connection, null, "p.id = $1", [packageId], false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a package.</summary>
    /// <param name="key">The package.</param>
    /// <param name="accountId">The account it belongs to, or <c>null</c>.</param>
    /// <param name="scheme">Its scheme, or <c>null</c> to leave it to the claim's default or the first request.</param>
    /// <param name="isPrivate">Whether reading its versions needs a token.</param>
    /// <param name="actor">Who asked.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The created package.</returns>
    /// <exception cref="ManagementException">It exists.</exception>
    public Task<PackageInfo> CreateAsync(PackageKey key, long? accountId, VersioningScheme? scheme, bool isPrivate, string actor, CancellationToken cancellationToken) =>
        this.CreateAsync(key, accountId, scheme, isPrivate, [], actor, cancellationToken);

    /// <summary>
    /// Creates a package with its default expected feeds (ADR 0017). With feeds, the same transaction queues their
    /// import (<see cref="JobStore.ImportKey"/>, due now) before any feed is read, so every <c>next</c> and
    /// <c>record</c> reads them first until a sync succeeds, whichever request or instance it comes from.
    /// </summary>
    /// <param name="key">The package.</param>
    /// <param name="accountId">The account it belongs to, or <c>null</c>.</param>
    /// <param name="scheme">Its scheme, or <c>null</c> to leave it to the claim's default or the first request.</param>
    /// <param name="isPrivate">Whether reading its versions needs a token.</param>
    /// <param name="defaultFeeds">Its default expected feeds; none for a package without.</param>
    /// <param name="actor">Who asked.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The created package.</returns>
    /// <exception cref="ManagementException">It exists, or a feed is invalid.</exception>
    public async Task<PackageInfo> CreateAsync(
        PackageKey key,
        long? accountId,
        VersioningScheme? scheme,
        bool isPrivate,
        IReadOnlyList<ExpectedFeed> defaultFeeds,
        string actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        FeedStore.Validate(defaultFeeds);
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var command = Sql.Command(
            connection,
            transaction,
            """
            insert into packages (ecosystem, name, normalized_name, account_id, scheme, is_private)
            values ($1, $2, $3, $4, coalesce($5, (
                select c.default_scheme from claims c
                where c.account_id = $4 and c.default_scheme is not null and c.ecosystem in ($1, '*')
                  and (c.normalized_pattern = lower($3) or (c.is_prefix and starts_with(lower($3), c.normalized_pattern)))
                order by c.is_prefix, length(c.normalized_pattern) desc
                limit 1)), $6)
            on conflict (ecosystem, normalized_name) do nothing
            """,
            key.Ecosystem,
            key.Name,
            key.NormalizedName,
            accountId,
            scheme?.Name,
            isPrivate))
        {
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                throw new ManagementException(ManagementError.PackageExists, $"{key} exists.");
            }
        }

        var created = (await ReadAsync(connection, transaction, key, false, cancellationToken).ConfigureAwait(false))!;
        await AuditLog.AppendAsync(connection, transaction, actor, "package.created", key.ToString(), AuditLog.Details(("scheme", created.Scheme?.Name)), cancellationToken).ConfigureAwait(false);
        if (defaultFeeds.Count > 0)
        {
            await FeedStore.AddDefaultsAsync(connection, transaction, key, created.Id, defaultFeeds, actor, cancellationToken).ConfigureAwait(false);
            created = (await ReadAsync(connection, transaction, key, false, cancellationToken).ConfigureAwait(false))!;
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return created;
    }

    /// <summary>
    /// Changes a package's settings. A new scheme must continue above every allocated and observed version: for
    /// <c>three-part</c> and <c>four-part</c> from <see cref="PackageUpdate.Line"/>, for calendar schemes from the
    /// current period (ADR 0010). A patch step above 1 needs <c>three-part</c>, and the scheme can't change away from
    /// it while the step is above 1 (ADR 0023).
    /// </summary>
    /// <param name="key">The package.</param>
    /// <param name="update">The changes.</param>
    /// <param name="actor">Who asked.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The updated package.</returns>
    /// <exception cref="ManagementException">The package doesn't exist or the change isn't allowed.</exception>
    /// <exception cref="VersioningException">The line doesn't suit the scheme.</exception>
    public async Task<PackageInfo> UpdateAsync(PackageKey key, PackageUpdate update, string actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(update);
        if (update.StableAllocationsPerHour is < 1 or > 10000)
        {
            throw new ManagementException(ManagementError.InvalidRequest, "'stableAllocationsPerHour' must be between 1 and 10000.");
        }

        if (update.PatchStep is { } requestedStep && !PatchSteps.IsValid(requestedStep))
        {
            throw new ManagementException(ManagementError.InvalidRequest, $"'patchStep' must be 1, 10 or 100; {requestedStep.ToString(CultureInfo.InvariantCulture)} isn't.");
        }

        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var package = await ReadAsync(connection, transaction, key, true, cancellationToken).ConfigureAwait(false)
            ?? throw new ManagementException(ManagementError.PackageNotFound, $"{key} doesn't exist.");
        CheckPatchStep(key, package, update);

        if (update.Scheme != null && update.Scheme != package.Scheme)
        {
            var line = await ChangeSchemeAsync(connection, transaction, package, update.Scheme, update.Line, cancellationToken).ConfigureAwait(false);
            await AuditLog.AppendAsync(
                connection,
                transaction,
                actor,
                "package.scheme-changed",
                key.ToString(),
                AuditLog.Details(("from", package.Scheme?.Name), ("to", update.Scheme.Name), ("line", line?.ToString())),
                cancellationToken).ConfigureAwait(false);
        }
        else if (update.Line is { } newLine)
        {
            await SetLineCoreAsync(connection, transaction, package, newLine, actor, cancellationToken).ConfigureAwait(false);
        }

        if (update.IsPrivate is { } isPrivate && isPrivate != package.IsPrivate)
        {
            await ExecuteAsync(connection, transaction, "update packages set is_private = $2 where id = $1", cancellationToken, package.Id, isPrivate).ConfigureAwait(false);
            await AuditLog.AppendAsync(connection, transaction, actor, "package.visibility", key.ToString(), AuditLog.Details(("private", isPrivate ? "true" : "false")), cancellationToken).ConfigureAwait(false);
        }

        if (update.StableAllocationsPerHour is { } limit && limit != package.StableAllocationsPerHour)
        {
            await ExecuteAsync(connection, transaction, "update packages set stable_allocations_per_hour = $2 where id = $1", cancellationToken, package.Id, limit).ConfigureAwait(false);
            await AuditLog.AppendAsync(connection, transaction, actor, "package.rate-limit", key.ToString(), AuditLog.Details(("stableAllocationsPerHour", limit.ToString(CultureInfo.InvariantCulture))), cancellationToken).ConfigureAwait(false);
        }

        if (update.PatchStep is { } step && step != package.PatchStep)
        {
            await ExecuteAsync(connection, transaction, "update packages set patch_step = $2 where id = $1", cancellationToken, package.Id, step).ConfigureAwait(false);
            await AuditLog.AppendAsync(connection, transaction, actor, "package.patch-step", key.ToString(), AuditLog.Details(("patchStep", step.ToString(CultureInfo.InvariantCulture))), cancellationToken).ConfigureAwait(false);
        }

        var updated = (await ReadAsync(connection, transaction, key, false, cancellationToken).ConfigureAwait(false))!;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return updated;
    }

    /// <summary>Sets the current line by hand (<c>PUT …/line</c>). Not for calendar schemes, whose line follows the date.</summary>
    /// <param name="key">The package.</param>
    /// <param name="line">The line.</param>
    /// <param name="actor">Who asked.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The updated package.</returns>
    /// <exception cref="ManagementException">The package doesn't exist.</exception>
    /// <exception cref="VersioningException">The scheme has no manual line, or the line doesn't suit it.</exception>
    public async Task<PackageInfo> SetLineAsync(PackageKey key, Line line, string actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var package = await ReadAsync(connection, transaction, key, true, cancellationToken).ConfigureAwait(false)
            ?? throw new ManagementException(ManagementError.PackageNotFound, $"{key} doesn't exist.");
        await SetLineCoreAsync(connection, transaction, package, line, actor, cancellationToken).ConfigureAwait(false);
        var updated = (await ReadAsync(connection, transaction, key, false, cancellationToken).ConfigureAwait(false))!;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return updated;
    }

    /// <summary>Lists allocated versions, newest first.</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="status">Only this feed status, or <c>null</c>.</param>
    /// <param name="stage">Only this stage, or <c>null</c>.</param>
    /// <param name="before">Only allocations with a smaller ID (the paging cursor), or <c>null</c>.</param>
    /// <param name="limit">The page size.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The versions.</returns>
    public async Task<IReadOnlyList<VersionEntry>> ListVersionsAsync(long packageId, string? status, string? stage, long? before, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadVersionsAsync(
            connection,
            "where package_id = $1 and ($2::text is null or feed_status = $2) and ($3::text is null or stage = $3) and ($4::bigint is null or id < $4) order by id desc limit $5",
            [packageId, status, stage, before, Math.Clamp(limit, 1, 1000)],
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists the package's releases newest version first (ADR 0021): its allocations and the versions it only imported
    /// or saw on a feed, one entry per version, with the commit each was built from. <c>vnr</c> picks its release base
    /// from them. An allocation without a commit takes one an import of the same version knows; when imports disagree,
    /// the first one imported wins. The database filters, orders and limits stable lists; a list with prereleases is
    /// ordered here, since SQL can't order prerelease labels as versions do.
    /// </summary>
    /// <param name="packageId">The package.</param>
    /// <param name="scheme">The package's scheme, which decides the line of an observed version.</param>
    /// <param name="stableOnly">Whether to leave out prereleases (allocations are always stable).</param>
    /// <param name="withCommitOnly">Whether to leave out versions without a commit.</param>
    /// <param name="limit">The most entries, 1 to 1000.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The versions, newest first.</returns>
    public async Task<IReadOnlyList<VersionEntry>> ListReleasesAsync(long packageId, VersioningScheme? scheme, bool stableOnly, bool withCommitOnly, int limit, CancellationToken cancellationToken)
    {
        limit = Math.Clamp(limit, 1, 1000);
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(
            connection,
            null,
            $"""
            select * from (
                {AllocationColumns}, coalesce(a.commit_sha, (
                           select o.commit_sha from observations o
                           where o.package_id = a.package_id and o.normalized_version = a.normalized_version and o.commit_sha is not null
                           order by o.first_seen_at, o.id limit 1)) as commit_sha,
                       a.major, a.minor, a.patch, a.revision, false as is_prerelease
                from allocations a where a.package_id = $1
                union all
                select 0, o.normalized_version, min(o.full_version), null, '', 'None', 'observed', null, min(o.first_seen_at),
                       bool_or(e.feed is not null) or not exists (select 1 from expected_feeds f where f.package_id = $1),
                       (array_agg(o.commit_sha order by o.first_seen_at, o.id) filter (where o.commit_sha is not null))[1],
                       min(o.major), min(o.minor), min(o.patch), min(o.revision), bool_and(o.is_prerelease)
                from observations o
                left join expected_feeds e on e.package_id = o.package_id and e.feed = o.feed
                where o.package_id = $1 and (not $2 or not o.is_prerelease)
                  and not exists (select 1 from allocations a where a.package_id = o.package_id and a.normalized_version = o.normalized_version)
                group by o.normalized_version
            ) r
            where (not $3 or r.commit_sha is not null)
            order by r.major desc, r.minor desc, r.patch desc, r.revision desc, r.is_prerelease
            limit $4::integer
            """,
            packageId,
            stableOnly,
            withCommitOnly,
            stableOnly ? limit : null);
        var mode = (scheme ?? VersioningScheme.ThreePart).CountingMode;
        var entries = new List<(NuGetVersion Version, VersionEntry Entry)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var entry = ReadVersion(reader, 10);
            if (!NuGetVersion.TryParse(entry.FullVersion, out var version))
            {
                continue;
            }

            entries.Add((version, entry.Id == 0 ? entry with { Line = Line.Of(version, mode).ToString() } : entry));
        }

        return [.. entries.OrderByDescending(x => x.Version, VersionComparer.Version).Take(limit).Select(x => x.Entry)];
    }

    /// <summary>
    /// Looks up one version, ignoring metadata. A version Versioneer has never seen (neither allocated nor observed)
    /// has the status <c>unknown</c>; use <see cref="FindVersionAsync"/> to tell it apart (ADR 0017: 404).
    /// </summary>
    /// <param name="packageId">The package.</param>
    /// <param name="version">The version.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What is known about it.</returns>
    public async Task<VersionLookup> GetVersionAsync(long packageId, NuGetVersion version, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(version);
        return await this.FindVersionAsync(packageId, version, cancellationToken).ConfigureAwait(false)
            ?? new VersionLookup(version.ToNormalizedString(), "unknown", null, []);
    }

    /// <summary>Looks up one version, ignoring metadata.</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="version">The version.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// What is known about it, or <c>null</c> when Versioneer has never seen it: neither allocated nor observed on a
    /// feed or import (<c>VersionNotFound</c>, ADR 0017).
    /// </returns>
    public async Task<VersionLookup?> FindVersionAsync(long packageId, NuGetVersion version, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(version);
        var normalized = PostgresVersionStoreSession.NormalizeVersion(version);
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var allocation = await ReadVersionsAsync(connection, "where package_id = $1 and normalized_version = $2", [packageId, normalized], cancellationToken).ConfigureAwait(false);
        var feeds = new List<string>();
        await using (var command = Sql.Command(connection, null, "select feed from observations where package_id = $1 and normalized_version = $2 order by feed", packageId, normalized))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                feeds.Add(reader.GetString(0));
            }
        }

        var entry = allocation is [var first, ..] ? first : null;
        if (entry == null && feeds.Count == 0)
        {
            return null;
        }

        return new VersionLookup(version.ToNormalizedString(), entry?.Status ?? "observed", entry, feeds);
    }

    /// <summary>Gets the latest version, from allocations and observations.</summary>
    /// <param name="packageId">The package.</param>
    /// <param name="scheme">The package's scheme, which decides what a line is.</param>
    /// <param name="line">Only versions in this line, or <c>null</c>.</param>
    /// <param name="includePrerelease">Whether observed prereleases count.</param>
    /// <param name="seenOnly">
    /// Whether only versions seen on one of the package's expected feeds count (ADR 0017): <c>seen</c> allocations,
    /// and observations from an expected feed, not imports from git tags, files or other feeds.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The latest full version, or <c>null</c>.</returns>
    public async Task<string?> GetLatestAsync(long packageId, VersioningScheme? scheme, Line? line, bool includePrerelease, bool seenOnly, CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(
            connection,
            null,
            """
            select full_version from allocations where package_id = $1 and (not $2 or feed_status = 'seen')
            union all
            select o.full_version from observations o
            where o.package_id = $1 and ($3 or not o.is_prerelease)
              and (not $2 or exists (select 1 from expected_feeds f where f.package_id = o.package_id and f.feed = o.feed))
            """,
            packageId,
            seenOnly,
            includePrerelease);
        NuGetVersion? latest = null;
        var mode = (scheme ?? VersioningScheme.ThreePart).CountingMode;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (NuGetVersion.TryParse(reader.GetString(0), out var version)
                && (line == null || line.Value.For(mode).Contains(version))
                && (latest == null || VersionComparer.Default.Compare(version, latest) > 0))
            {
                latest = version;
            }
        }

        return latest?.ToFullString();
    }

    /// <summary>
    /// Imports versions from a registry, git tags or a list (plan §4.1, ADR 0011, ADR 0016) as observations.
    /// Idempotent: a version imported before from the same source gets the state and publish time it has now (a
    /// version yanked later), keeping when it was first seen; a version without a state (<c>null</c>: not known) is
    /// imported as listed and never overwrites a state, and a missing publish time never overwrites a known one.
    /// Creates the package if needed, with its claim's default scheme, sets its line when it has a scheme but no line
    /// yet, and otherwise never sets the scheme.
    /// </summary>
    /// <param name="key">The package.</param>
    /// <param name="ecosystem">Its ecosystem, which parses the versions.</param>
    /// <param name="accountId">The account a new package is created under.</param>
    /// <param name="source">Where the versions come from.</param>
    /// <param name="versions">The versions.</param>
    /// <param name="actor">Who asked.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The result.</returns>
    /// <exception cref="ManagementException">The request is invalid.</exception>
    public async Task<ImportResult> ImportAsync(
        PackageKey key,
        IEcosystem ecosystem,
        long? accountId,
        ImportSource source,
        IReadOnlyList<ImportedVersion> versions,
        string actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(ecosystem);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(versions);
        if (!ImportSource.Types.Contains(source.Type))
        {
            throw new ManagementException(ManagementError.InvalidRequest, $"'{source.Type}' isn't a source type. Use one of {ImportSource.TypeList}.");
        }

        if (versions.Count > MaxImportSize)
        {
            throw new ManagementException(ManagementError.InvalidRequest, $"An import takes at most {MaxImportSize} versions; send the rest in another request.");
        }

        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // A new package takes the default scheme of the most specific claim that covers it, like a first next (ADR 0010).
        await ExecuteAsync(
            connection,
            transaction,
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
            cancellationToken,
            key.Ecosystem,
            key.Name,
            key.NormalizedName,
            accountId).ConfigureAwait(false);
        var package = (await ReadAsync(connection, transaction, key, true, cancellationToken).ConfigureAwait(false))!;

        var skipped = new List<SkippedVersion>();
        int imported = 0, alreadyKnown = 0;
        var hasFourParts = false;
        NuGetVersion? highestStable = null;
        foreach (var item in versions)
        {
            if (ObservationWriter.Check(item, ecosystem, out var parsed) is { } reason)
            {
                skipped.Add(new SkippedVersion(item.Version ?? string.Empty, reason));
                continue;
            }

            var version = parsed!;
            hasFourParts |= version.Revision != 0;
            if (await ObservationWriter.UpsertAsync(connection, transaction, package.Id, source.FeedId, version, item.State, item.PublishedAt, item.Commit, cancellationToken).ConfigureAwait(false))
            {
                imported++;
            }
            else
            {
                alreadyKnown++;
            }

            if (!version.IsPrerelease && (package.Scheme == null || package.Scheme.Fits(version))
                && (highestStable == null || VersionComparer.Version.Compare(version, highestStable) > 0))
            {
                highestStable = version;
            }
        }

        Line? line = package.CurrentLine;
        if (package.Scheme is { ManualLine: true } scheme && line == null && highestStable != null)
        {
            line = scheme.LineOf(highestStable);
            await ExecuteAsync(connection, transaction, "update packages set current_line = $2 where id = $1", cancellationToken, package.Id, line.Value.ToString()).ConfigureAwait(false);
        }

        await AuditLog.AppendAsync(
            connection,
            transaction,
            actor,
            "package.imported",
            key.ToString(),
            AuditLog.Details(("source", source.FeedId), ("imported", imported.ToString(CultureInfo.InvariantCulture)), ("skipped", skipped.Count.ToString(CultureInfo.InvariantCulture))),
            cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ImportResult(imported, alreadyKnown, skipped, line?.ToString(), hasFourParts ? VersioningScheme.FourPartName : VersioningScheme.ThreePartName);
    }

    private static async Task SetLineCoreAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PackageInfo package, Line line, string actor, CancellationToken cancellationToken)
    {
        var scheme = package.Scheme ?? throw new VersioningException(VersioningError.SchemeRequired, $"{package.Ecosystem}/{package.Name} has no scheme yet; set one first.");
        if (!scheme.ManualLine)
        {
            throw new VersioningException(VersioningError.OperationNotSupportedForScheme, $"{scheme} has no manual line: its line follows the date.");
        }

        CheckLineShape(scheme, line);
        await ExecuteAsync(
            connection,
            transaction,
            "update packages set current_line = $2, last_bump_kind = null, last_bump_line = null, last_bump_at = null where id = $1",
            cancellationToken,
            package.Id,
            line.ToString()).ConfigureAwait(false);
        await AuditLog.AppendAsync(
            connection,
            transaction,
            actor,
            "package.line-set",
            $"{package.Ecosystem}/{package.Name}",
            AuditLog.Details(("from", package.CurrentLine?.ToString()), ("to", line.ToString())),
            cancellationToken).ConfigureAwait(false);
    }

    private static void CheckLineShape(VersioningScheme scheme, Line line)
    {
        if (line.IsRevisionLine != (scheme.PartCount == 4))
        {
            throw new VersioningException(
                VersioningError.InvalidRequest,
                scheme.PartCount == 4 ? $"A {scheme} line has three numbers, e.g. 1.2.3." : $"A {scheme} line has two numbers, e.g. 1.2.");
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken, params object?[] parameters)
    {
        await using var command = Sql.Command(connection, transaction, sql, parameters);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Task<PackageInfo?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, PackageKey key, bool forUpdate, CancellationToken cancellationToken) =>
        ReadAsync(connection, transaction, "p.ecosystem = $1 and p.normalized_name = $2", [key.Ecosystem, key.NormalizedName], forUpdate, cancellationToken);

    private static async Task<PackageInfo?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string where, object?[] parameters, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(
            connection,
            transaction,
            $"""
            select p.id, p.ecosystem, p.name, p.scheme, p.current_line, p.is_private, p.account_id, a.name,
                   p.stable_allocations_per_hour, p.has_expected_feed, p.created_at, p.patch_step
            from packages p left join accounts a on a.id = p.account_id
            where {where}
            {(forUpdate ? "for update of p" : string.Empty)}
            """,
            parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new PackageInfo(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : VersioningScheme.Parse(reader.GetString(3)),
            reader.IsDBNull(4) ? null : Line.TryParse(reader.GetString(4), out var line) ? line : null,
            reader.GetBoolean(5),
            reader.IsDBNull(6) ? null : reader.GetInt64(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.GetInt32(8),
            reader.GetBoolean(9),
            reader.GetDateTime(10),
            reader.GetInt32(11));
    }

    private static async Task<IReadOnlyList<VersionEntry>> ReadVersionsAsync(NpgsqlConnection connection, string where, object?[] parameters, CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(connection, null, $"{AllocationColumns}, a.commit_sha from allocations a {where}", parameters);
        var entries = new List<VersionEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadVersion(reader, 10));
        }

        return entries;
    }

    /// <summary>Reads a row that starts with <see cref="AllocationColumns"/>.</summary>
    /// <param name="reader">The reader, on the row.</param>
    /// <param name="commitColumn">The column of the commit.</param>
    /// <returns>The entry.</returns>
    private static VersionEntry ReadVersion(NpgsqlDataReader reader, int commitColumn)
    {
        var fullVersion = reader.GetString(2);
        var id = reader.GetInt64(0);
        return new VersionEntry(
            id,
            NuGetVersion.TryParse(fullVersion, out var parsed) ? parsed.ToNormalizedString() : reader.GetString(1),
            fullVersion,
            reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.GetDateTime(8),
            reader.IsDBNull(commitColumn) ? null : reader.GetString(commitColumn),
            reader.GetBoolean(9),
            id == 0 ? null : id);
    }

    /// <summary>
    /// Checks the patch step against the scheme the package has after the update (ADR 0023): a step above 1 needs
    /// <c>three-part</c>, since four-part has its revision for hotfixes and a calendar line follows the date.
    /// </summary>
    private static void CheckPatchStep(PackageKey key, PackageInfo package, PackageUpdate update)
    {
        var step = update.PatchStep ?? package.PatchStep;
        var scheme = update.Scheme ?? package.Scheme;
        if (step == PatchSteps.Default || scheme?.Kind == SchemeKind.ThreePart)
        {
            return;
        }

        if (update.PatchStep == null)
        {
            throw new ManagementException(
                ManagementError.SchemeChangeRejected,
                $"{key} counts its patches in steps of {step.ToString(CultureInfo.InvariantCulture)}, which only {VersioningScheme.ThreePartName} has: set 'patchStep' to 1 to change to {scheme}.");
        }

        var detail = scheme == null
            ? $"{key} has no scheme yet: a 'patchStep' above 1 needs {VersioningScheme.ThreePartName}. Set 'scheme' with it."
            : $"{key} uses {scheme}: a 'patchStep' above 1 needs {VersioningScheme.ThreePartName}. Four-part has the revision for hotfixes, and a calendar line follows the date.";
        throw new ManagementException(ManagementError.InvalidRequest, detail);
    }

    private static async Task<Line?> ChangeSchemeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PackageInfo package,
        VersioningScheme scheme,
        Line? requestedLine,
        CancellationToken cancellationToken)
    {
        NuGetVersion? highest = null;
        await using (var command = Sql.Command(
            connection,
            transaction,
            "select full_version from allocations where package_id = $1 union all select full_version from observations where package_id = $1 and not is_prerelease",
            package.Id))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (NuGetVersion.TryParse(reader.GetString(0), out var version) && (highest == null || VersionComparer.Version.Compare(version, highest) > 0))
                {
                    highest = version;
                }
            }
        }

        Line? line;
        if (scheme.ManualLine)
        {
            if (requestedLine is { } given)
            {
                CheckLineShape(scheme, given);
                line = given;
            }
            else if (highest == null)
            {
                line = null;
            }
            else
            {
                throw new ManagementException(
                    ManagementError.SchemeChangeRejected,
                    $"Changing to {scheme} needs the line to continue in ('line'), above {highest.ToNormalizedString()}.");
            }
        }
        else
        {
            line = scheme.Pattern!.LineAt(await GetUtcNowAsync(connection, transaction, cancellationToken).ConfigureAwait(false));
        }

        if (highest != null && line != null && VersionComparer.Version.Compare(line.Value.ToVersion(), highest) <= 0)
        {
            throw new ManagementException(
                ManagementError.SchemeChangeRejected,
                $"{scheme} would continue at {line.Value.ToVersion().ToNormalizedString()}, which isn't above the existing {highest.ToNormalizedString()}.");
        }

        await ExecuteAsync(
            connection,
            transaction,
            "update packages set scheme = $2, current_line = $3, last_bump_kind = null, last_bump_line = null, last_bump_at = null where id = $1",
            cancellationToken,
            package.Id,
            scheme.Name,
            line?.ToString()).ConfigureAwait(false);
        return line;
    }

    private static async Task<DateTime> GetUtcNowAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(connection, transaction, "select clock_timestamp()");
        return DateTime.SpecifyKind((DateTime)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!, DateTimeKind.Utc);
    }
}
