// --------------------------------------------------------------------------------------------------------------------
// <copyright file="MigrationRunnerTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Versioneer.Development.Testing;

public class MigrationRunnerTests
{
    [Test]
    [RequiresPostgres]
    public async Task Migrations_are_applied_once()
    {
        await using var database = await ScratchDatabase.CreateAsync();
        await using var dataSource = database.CreateDataSource();

        var first = await MigrationRunner.MigrateAsync(dataSource, CancellationToken.None);
        var second = await MigrationRunner.MigrateAsync(dataSource, CancellationToken.None);

        first.Should().Equal(MigrationRunner.Migrations);
        first.Should().Contain("0001_versions");
        second.Should().BeEmpty();
    }

    [Test]
    [RequiresPostgres]
    public async Task Instances_starting_at_the_same_time_migrate_once()
    {
        await using var database = await ScratchDatabase.CreateAsync();
        var dataSources = Enumerable.Range(0, 5).Select(_ => database.CreateDataSource()).ToList();
        try
        {
            var results = await Task.WhenAll(dataSources.Select(x => MigrationRunner.MigrateAsync(x, CancellationToken.None)));

            results.SelectMany(x => x).Should().Equal(MigrationRunner.Migrations);
        }
        finally
        {
            foreach (var dataSource in dataSources)
            {
                await dataSource.DisposeAsync();
            }
        }
    }
}
