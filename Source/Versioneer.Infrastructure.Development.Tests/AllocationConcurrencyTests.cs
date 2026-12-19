// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AllocationConcurrencyTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Npgsql;
using NuGet.Versioning;
using TUnit.Core;
using Versioneer.Development.Testing;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Versioning;

/// <summary>
/// Allocation against PostgreSQL from two "instances": two services, each with its own data source and connection
/// pool, sharing one database (plan §12.1). The server-level two-instance test is in Versioneer.Server.Development.Tests.
/// </summary>
[ClassDataSource<MigratedDatabaseFixture>(Shared = SharedType.PerClass)]
public sealed class AllocationConcurrencyTests
{
    private readonly MigratedDatabaseFixture fixture;
    private NpgsqlDataSource? instanceA;
    private NpgsqlDataSource? instanceB;
    private NextVersionService? serviceA;
    private NextVersionService? serviceB;

    public AllocationConcurrencyTests(MigratedDatabaseFixture fixture)
    {
        this.fixture = fixture;
    }

    [Before(Test)]
    public Task InitializeAsync()
    {
        if (this.fixture.DataSource != null)
        {
            this.instanceA = this.fixture.Database.CreateDataSource();
            this.instanceB = this.fixture.Database.CreateDataSource();
            this.serviceA = new NextVersionService(new PostgresVersionStore(this.instanceA), EcosystemRegistry.Default);
            this.serviceB = new NextVersionService(new PostgresVersionStore(this.instanceB), EcosystemRegistry.Default);
        }

        return Task.CompletedTask;
    }

    [After(Test)]
    public async Task DisposeAsync()
    {
        if (this.instanceA != null)
        {
            await this.instanceA.DisposeAsync();
        }

        if (this.instanceB != null)
        {
            await this.instanceB.DisposeAsync();
        }
    }

    [Test]
    [RequiresPostgres]
    public async Task Parallel_stable_requests_on_two_instances_get_distinct_increasing_versions()
    {
        const int count = 50;
        await this.serviceA!.NextAsync(Stable("Parallel.Stable", "1.2"), CancellationToken.None);

        var results = await Task.WhenAll(Enumerable.Range(0, count).Select(i => Task.Run(() =>
            this.Service(i).NextAsync(Stable("Parallel.Stable", null), CancellationToken.None))));

        var patches = results.Select(x => NuGetVersion.Parse(x.Version)).Select(x => x.Patch).Order().ToList();
        patches.Should().Equal(Enumerable.Range(1, count), "every request gets its own number and none fail, so there are no gaps");
        results.Should().OnlyContain(x => x.Allocated && x.Line == "1.2");
    }

    [Test]
    [RequiresPostgres]
    public async Task Parallel_prereleases_on_two_instances_get_distinct_labels()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() =>
            this.Service(i).NextAsync(Stable("Parallel.Prerelease", "1.0") with { IsStable = false, Stage = "dev" }, CancellationToken.None))));

        results.Select(x => x.Version).Should().OnlyHaveUniqueItems();
        results.Should().OnlyContain(x => !x.Allocated);
    }

    [Test]
    [RequiresPostgres]
    public async Task Parallel_attempts_of_one_run_get_one_version()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Task.Run(() =>
            this.Service(i).NextAsync(Stable("Parallel.Rerun", "3.1") with { RunIdentity = "repo-42/run-1000" }, CancellationToken.None))));

        results.Select(x => x.Version).Distinct().Should().ContainSingle().Which.Should().Be("3.1.0");
        results.Count(x => !x.Reused).Should().Be(1);
        (await this.CountAllocationsAsync("parallel.rerun")).Should().Be(1);
    }

    [Test]
    [RequiresPostgres]
    public async Task Concurrent_first_requests_create_the_package_once()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Task.Run(() =>
            this.Service(i).NextAsync(Stable("Parallel.Create", "1.0"), CancellationToken.None))));

        results.Select(x => x.Version).Should().OnlyHaveUniqueItems();
        await using var command = this.fixture.DataSource.CreateCommand("select count(*) from packages where normalized_name = 'parallel.create'");
        ((long)(await command.ExecuteScalarAsync())!).Should().Be(1);
    }

    [Test]
    [RequiresPostgres]
    public async Task Rate_limit_holds_across_instances()
    {
        await this.serviceA!.NextAsync(Stable("Limited", "1.0"), CancellationToken.None);
        await using (var command = this.fixture.DataSource.CreateCommand("update packages set stable_allocations_per_hour = 3 where normalized_name = 'limited'"))
        {
            await command.ExecuteNonQueryAsync();
        }

        await this.serviceB!.NextAsync(Stable("Limited", null), CancellationToken.None);
        await this.serviceA.NextAsync(Stable("Limited", null), CancellationToken.None);
        var act = () => this.serviceB.NextAsync(Stable("Limited", null), CancellationToken.None);

        (await act.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.RateLimited);
    }

    [Test]
    [RequiresPostgres]
    public async Task Line_state_is_shared_between_instances()
    {
        await this.serviceA!.NextAsync(Stable("Shared.Line", "1.2"), CancellationToken.None);

        var bumped = await this.serviceB!.NextAsync(Stable("Shared.Line", null) with { Bump = Bump.Major }, CancellationToken.None);
        var retried = await this.serviceA.NextAsync(Stable("Shared.Line", null) with { Bump = Bump.Major }, CancellationToken.None);
        var next = await this.serviceB.NextAsync(Stable("Shared.Line", null), CancellationToken.None);

        bumped.Version.Should().Be("2.0.0");
        retried.Version.Should().Be("2.0.1", "a repeated major bump within 24 hours, with no feed, continues the line");
        next.Version.Should().Be("2.0.2");
        next.CurrentLine.Should().Be("2.0");
    }

    [Test]
    [RequiresPostgres]
    public async Task Observed_versions_raise_the_counter()
    {
        await this.serviceA!.NextAsync(Stable("Observed", "1.2"), CancellationToken.None);
        await using (var command = this.fixture.DataSource.CreateCommand(
            """
            insert into observations (package_id, feed, major, minor, patch, revision, is_prerelease, normalized_version, full_version)
            select id, 'nuget.org', 1, 2, 9, 0, false, '1.2.9', '1.2.9' from packages where normalized_name = 'observed'
            """))
        {
            await command.ExecuteNonQueryAsync();
        }

        (await this.serviceB!.NextAsync(Stable("Observed", null), CancellationToken.None)).Version.Should().Be("1.2.10");
    }

    [Test]
    [RequiresPostgres]
    public async Task Failed_requests_leave_nothing_behind()
    {
        var act = () => this.serviceA!.NextAsync(Stable("Rolled.Back", null), CancellationToken.None);

        (await act.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.BaseRequired);
        (await this.CountAllocationsAsync("rolled.back")).Should().Be(0);
        (await this.serviceB!.NextAsync(Stable("Rolled.Back", "1.0"), CancellationToken.None)).Version.Should().Be("1.0.0");
    }

    private static NextVersionRequest Stable(string name, string? baseVersion) =>
        new("nuget", name, "three-part", baseVersion, Bump.None, "production", true);

    private NextVersionService Service(int index) => index % 2 == 0 ? this.serviceA! : this.serviceB!;

    private async Task<long> CountAllocationsAsync(string normalizedName)
    {
        await using var command = this.fixture.DataSource.CreateCommand(
            "select count(*) from allocations a join packages p on p.id = a.package_id where p.normalized_name = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = normalizedName });
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
