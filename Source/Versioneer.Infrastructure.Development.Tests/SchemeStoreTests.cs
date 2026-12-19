// --------------------------------------------------------------------------------------------------------------------
// <copyright file="SchemeStoreTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

using System;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Npgsql;
using TUnit.Core;
using Versioneer.Development.Testing;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Versioning;

/// <summary>Schemes and recorded versions against PostgreSQL (ADR 0010).</summary>
[ClassDataSource<MigratedDatabaseFixture>(Shared = SharedType.PerClass)]
public sealed class SchemeStoreTests
{
    private readonly MigratedDatabaseFixture fixture;

    public SchemeStoreTests(MigratedDatabaseFixture fixture)
    {
        this.fixture = fixture;
    }

    private NextVersionService Service => new(new PostgresVersionStore(this.fixture.DataSource), EcosystemRegistry.Default);

    [Test]
    [RequiresPostgres]
    public async Task Scheme_is_stored_by_the_first_request_and_checked_afterwards()
    {
        var first = await this.Service.NextAsync(Stable("Scheme.Stored", "three-part", "1.2"), CancellationToken.None);
        var second = await this.Service.NextAsync(Stable("Scheme.Stored", null, null), CancellationToken.None);
        var act = () => this.Service.NextAsync(Stable("Scheme.Stored", "four-part", "1.2.3"), CancellationToken.None);

        first.Scheme.Should().Be("three-part");
        second.Version.Should().Be("1.2.1");
        (await act.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.SchemeMismatch);
    }

    [Test]
    [RequiresPostgres]
    public async Task Failed_request_does_not_store_the_scheme()
    {
        var act = () => this.Service.NextAsync(Stable("Scheme.RolledBack", "three-part", null), CancellationToken.None);

        (await act.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.BaseRequired);
        var retry = () => this.Service.NextAsync(Stable("Scheme.RolledBack", null, "1.0"), CancellationToken.None);
        (await retry.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.SchemeRequired);
    }

    [Test]
    [RequiresPostgres]
    public async Task Calendar_line_comes_from_the_database_clock()
    {
        var expectedLine = VersioningScheme.Parse("calendar:YYYY.MM.N").Pattern!.LineAt(DateTime.UtcNow);

        var first = await this.Service.NextAsync(Stable("Scheme.Calendar", "calendar:YYYY.MM.N", null), CancellationToken.None);
        var second = await this.Service.NextAsync(Stable("Scheme.Calendar", null, null), CancellationToken.None);

        first.Version.Should().Be($"{expectedLine}.0");
        second.Version.Should().Be($"{expectedLine}.1");
        second.CurrentLine.Should().Be(expectedLine.ToString());
    }

    [Test]
    [RequiresPostgres]
    public async Task Recorded_version_counts_and_observed_versions_cannot_be_recorded()
    {
        await this.Service.NextAsync(Stable("Scheme.Record", "three-part", "1.2"), CancellationToken.None);
        await this.ObserveAsync("scheme.record", "1.2.20");

        var recorded = await this.Service.RecordAsync(new RecordVersionRequest("nuget", "Scheme.Record", "1.2.9", Actor: "test"), CancellationToken.None);
        var observed = () => this.Service.RecordAsync(new RecordVersionRequest("nuget", "Scheme.Record", "1.2.20"), CancellationToken.None);
        var next = await this.Service.NextAsync(Stable("Scheme.Record", null, null), CancellationToken.None);

        recorded.Allocated.Should().BeTrue();
        (await observed.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.VersionExists);
        next.Version.Should().Be("1.2.21");
    }

    private static NextVersionRequest Stable(string name, string? scheme, string? baseVersion) =>
        new("nuget", name, scheme, baseVersion, Bump.None, "production", true);

    private async Task ObserveAsync(string normalizedName, string version)
    {
        var parsed = NuGet.Versioning.NuGetVersion.Parse(version);
        await using var command = this.fixture.DataSource.CreateCommand(
            """
            insert into observations (package_id, feed, major, minor, patch, revision, is_prerelease, normalized_version, full_version)
            select id, 'test-feed', $2, $3, $4, 0, false, $5, $5 from packages where ecosystem = 'nuget' and normalized_name = $1
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = normalizedName });
        command.Parameters.Add(new NpgsqlParameter { Value = parsed.Major });
        command.Parameters.Add(new NpgsqlParameter { Value = parsed.Minor });
        command.Parameters.Add(new NpgsqlParameter { Value = parsed.Patch });
        command.Parameters.Add(new NpgsqlParameter { Value = version });
        await command.ExecuteNonQueryAsync();
    }
}
