// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PostgresBumpVectorHarness.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.Testing;

using System;
using System.Threading.Tasks;
using Npgsql;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Versioning;
using Versioneer.Infrastructure;

/// <summary>
/// Runs bump vectors against <see cref="PostgresVersionStore"/>. The database clock can't be set, so cases that set the
/// time are left to the in-memory run, and prerelease timestamps aren't compared.
/// </summary>
public sealed class PostgresBumpVectorHarness(NpgsqlDataSource dataSource) : IBumpVectorHarness
{
    /// <summary>The feed ID of the expected feed a package with <see cref="BumpVectorState.HasExpectedFeed"/> gets, which <see cref="MarkSeenAsync"/> records on.</summary>
    public const string ExpectedFeedId = "nuget-v3:https://feed.test/v3/index.json";

    public bool HasClock => false;

    public async Task<IVersionStore> CreateStoreAsync(PackageKey key, BumpVectorState state, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(state);
        long packageId;
        await using (var command = dataSource.CreateCommand(
            "insert into packages (ecosystem, name, normalized_name, current_line, has_expected_feed, scheme, patch_step) values ($1, $2, $3, $4, $5, $6, $7) returning id"))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = key.Ecosystem });
            command.Parameters.Add(new NpgsqlParameter { Value = key.Name });
            command.Parameters.Add(new NpgsqlParameter { Value = key.NormalizedName });
            command.Parameters.Add(new NpgsqlParameter { Value = (object?)state.Line?.ToString() ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter { Value = state.HasExpectedFeed });
            command.Parameters.Add(new NpgsqlParameter { Value = (object?)state.Scheme?.Name ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter { Value = state.PatchStep });
            packageId = (long)(await command.ExecuteScalarAsync())!;
        }

        // Only observations from an expected feed count as seen (ADR 0017), so the feed MarkSeenAsync records on is one.
        if (state.HasExpectedFeed)
        {
            await using var command = dataSource.CreateCommand(
                "insert into expected_feeds (package_id, type, url, feed) values ($1, 'nuget-v3', 'https://feed.test/v3/index.json', $2)");
            command.Parameters.Add(new NpgsqlParameter { Value = packageId });
            command.Parameters.Add(new NpgsqlParameter { Value = ExpectedFeedId });
            await command.ExecuteNonQueryAsync();

            // The feed has seen the package before, in a line no case uses (Spec/README.md).
            var seen = BumpVectorRunner.SeenBeforeVersion;
            await using var observation = dataSource.CreateCommand(
                """
                insert into observations (package_id, feed, major, minor, patch, revision, is_prerelease, normalized_version, full_version)
                values ($1, $2, $3, $4, $5, $6, false, $7, $8)
                """);
            observation.Parameters.Add(new NpgsqlParameter { Value = packageId });
            observation.Parameters.Add(new NpgsqlParameter { Value = ExpectedFeedId });
            observation.Parameters.Add(new NpgsqlParameter { Value = seen.Major });
            observation.Parameters.Add(new NpgsqlParameter { Value = seen.Minor });
            observation.Parameters.Add(new NpgsqlParameter { Value = seen.Patch });
            observation.Parameters.Add(new NpgsqlParameter { Value = seen.Revision });
            observation.Parameters.Add(new NpgsqlParameter { Value = seen.ToNormalizedString().ToLowerInvariant() });
            observation.Parameters.Add(new NpgsqlParameter { Value = seen.ToFullString() });
            await observation.ExecuteNonQueryAsync();
        }

        foreach (var version in state.Known)
        {
            await using var command = dataSource.CreateCommand(
                """
                insert into allocations (package_id, line, major, minor, patch, revision, normalized_version, full_version, stage, bump, created_at)
                values ($1, $2, $3, $4, $5, $6, $7, $8, 'seed', 'None', '2000-01-01T00:00:00Z')
                """);
            command.Parameters.Add(new NpgsqlParameter { Value = packageId });
            command.Parameters.Add(new NpgsqlParameter { Value = (state.Scheme ?? VersioningScheme.ThreePart).LineOf(version).ToString() });
            command.Parameters.Add(new NpgsqlParameter { Value = version.Major });
            command.Parameters.Add(new NpgsqlParameter { Value = version.Minor });
            command.Parameters.Add(new NpgsqlParameter { Value = version.Patch });
            command.Parameters.Add(new NpgsqlParameter { Value = version.Revision });
            command.Parameters.Add(new NpgsqlParameter { Value = version.ToNormalizedString().ToLowerInvariant() });
            command.Parameters.Add(new NpgsqlParameter { Value = version.ToFullString() });
            await command.ExecuteNonQueryAsync();
        }

        if (state.SeenInLine && state.Line.HasValue)
        {
            await this.MarkSeenAsync(key, state.Line.Value);
        }

        return new PostgresVersionStore(dataSource);
    }

    public async Task MarkSeenAsync(PackageKey key, Line line)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var command = dataSource.CreateCommand(
            """
            insert into observations (package_id, feed, major, minor, patch, revision, is_prerelease, normalized_version, full_version)
            select a.package_id, $6, a.major, a.minor, a.patch, a.revision, false, a.normalized_version, a.full_version
            from allocations a join packages p on p.id = a.package_id
            where p.ecosystem = $1 and p.normalized_name = $2 and a.major = $3 and a.minor = $4 and ($5 < 0 or a.patch = $5)
            on conflict do nothing
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = key.Ecosystem });
        command.Parameters.Add(new NpgsqlParameter { Value = key.NormalizedName });
        command.Parameters.Add(new NpgsqlParameter { Value = line.Major });
        command.Parameters.Add(new NpgsqlParameter { Value = line.Minor });
        command.Parameters.Add(new NpgsqlParameter { Value = line.Patch ?? -1 });
        command.Parameters.Add(new NpgsqlParameter { Value = ExpectedFeedId });
        await command.ExecuteNonQueryAsync();
    }

    public void SetUtcNow(DateTime now) => throw new NotSupportedException("The database clock can't be set.");
}
