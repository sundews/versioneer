// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ObservationWriter.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Feeds;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NuGet.Versioning;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Ecosystems;
using Versioneer.Infrastructure.Packages;

/// <summary>
/// Writes observations: shared by imports (<see cref="PackageStore.ImportAsync"/>) and the watcher
/// (<see cref="FeedStore.RecordObservationsAsync"/>), so both have the same semantics (ADR 0016, ADR 0017).
/// </summary>
internal static class ObservationWriter
{
    /// <summary>The states an observation can have.</summary>
    public static readonly string[] States = ["listed", "unlisted", "yanked", "unpublished"];

    /// <summary>
    /// Checks a version to record: its state must be known or <c>null</c>, the ecosystem must accept the version, and
    /// its commit, if any, must be a full commit name (ADR 0021).
    /// </summary>
    /// <param name="item">The version.</param>
    /// <param name="ecosystem">The package's ecosystem.</param>
    /// <param name="version">The parsed version.</param>
    /// <returns><c>null</c> when it can be recorded, else why not: <c>InvalidState</c>, <c>InvalidCommit</c> or <c>InvalidVersion</c>.</returns>
    public static string? Check(ImportedVersion item, IEcosystem ecosystem, out NuGetVersion? version)
    {
        version = null;
        if (item.State != null && !States.Contains(item.State))
        {
            return "InvalidState";
        }

        if (!string.IsNullOrEmpty(item.Commit) && !CommitSha.TryNormalize(item.Commit, out _))
        {
            return "InvalidCommit";
        }

        if (string.IsNullOrWhiteSpace(item.Version) || !NuGetVersion.TryParse(item.Version, out version) || !ecosystem.IsValidVersion(item.Version))
        {
            version = null;
            return "InvalidVersion";
        }

        return null;
    }

    /// <summary>
    /// Inserts or updates one observation. A known version takes the state, publish time and commit it has now, unless
    /// they aren't known (<c>null</c>); it keeps <c>first_seen_at</c>. A new version without a state is listed.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="transaction">The transaction.</param>
    /// <param name="packageId">The package.</param>
    /// <param name="feed">The feed ID (<see cref="ImportSource.FeedId"/>).</param>
    /// <param name="version">The version.</param>
    /// <param name="state">Its state, or <c>null</c> when not known.</param>
    /// <param name="publishedAt">When it was published, or <c>null</c> when not known.</param>
    /// <param name="commit">The commit it was built from (checked by <see cref="Check"/>), or <c>null</c> when not known.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether the version was new for the feed.</returns>
    public static async Task<bool> UpsertAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long packageId,
        string feed,
        NuGetVersion version,
        string? state,
        DateTime? publishedAt,
        string? commit,
        CancellationToken cancellationToken)
    {
        // xmax is 0 only for a row this statement inserted; an unchanged row returns nothing.
        await using var command = Sql.Command(
            connection,
            transaction,
            """
            insert into observations (package_id, feed, major, minor, patch, revision, is_prerelease, normalized_version, full_version, state, published_at, commit_sha)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, coalesce($10::text, 'listed'), $11::timestamptz, $12::text)
            on conflict (package_id, feed, normalized_version) do update
                set state = coalesce($10::text, observations.state),
                    published_at = coalesce($11::timestamptz, observations.published_at),
                    commit_sha = coalesce($12::text, observations.commit_sha)
                where ($10::text is not null and observations.state <> $10::text)
                   or ($11::timestamptz is not null and observations.published_at is distinct from $11::timestamptz)
                   or ($12::text is not null and observations.commit_sha is distinct from $12::text)
            returning (xmax = 0)
            """,
            packageId,
            feed,
            version.Major,
            version.Minor,
            version.Patch,
            version.Revision,
            version.IsPrerelease,
            PostgresVersionStoreSession.NormalizeVersion(version),
            version.ToFullString(),
            state,
            publishedAt is { } value ? ToUtc(value) : null,
            CommitSha.TryNormalize(commit, out var normalizedCommit) ? normalizedCommit : null);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    /// <summary>Gets a time as UTC, which <c>timestamptz</c> needs; a time without a kind is taken as UTC already.</summary>
    /// <param name="value">The time.</param>
    /// <returns>The time in UTC.</returns>
    public static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
