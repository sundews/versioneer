// --------------------------------------------------------------------------------------------------------------------
// <copyright file="MigrationRunnerTests.cs" company="Sundews">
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
using Versioneer.Development.Testing;

public class MigrationRunnerTests
{
    [Test]
    public void Every_database_has_the_same_migrations() =>
        MigrationRunner.Migrations(DatabaseProvider.SqlServer).Should().Equal(MigrationRunner.Migrations(DatabaseProvider.Postgres)).And.StartWith("0001_initial");

    [Test]
    [Arguments(DatabaseProvider.Postgres)]
    [Arguments(DatabaseProvider.SqlServer)]
    public async Task Migrations_are_applied_once(DatabaseProvider provider)
    {
        Skip.Unless(TestDatabase.IsConfigured(provider), TestDatabase.SkipReason(provider));
        await using var scratch = await ScratchDatabase.CreateAsync(provider);
        await using var database = scratch.Open();

        var first = await MigrationRunner.MigrateAsync(database, CancellationToken.None);
        var second = await MigrationRunner.MigrateAsync(database, CancellationToken.None);

        first.Should().Equal(MigrationRunner.Migrations(provider));
        second.Should().BeEmpty();
    }

    [Test]
    [Arguments(DatabaseProvider.Postgres)]
    [Arguments(DatabaseProvider.SqlServer)]
    public async Task Instances_starting_at_the_same_time_migrate_once(DatabaseProvider provider)
    {
        Skip.Unless(TestDatabase.IsConfigured(provider), TestDatabase.SkipReason(provider));
        await using var scratch = await ScratchDatabase.CreateAsync(provider);
        var databases = Enumerable.Range(0, 5).Select(_ => scratch.Open()).ToList();
        try
        {
            var results = await Task.WhenAll(databases.Select(x => MigrationRunner.MigrateAsync(x, CancellationToken.None)));

            results.SelectMany(x => x).Should().Equal(MigrationRunner.Migrations(provider));
        }
        finally
        {
            foreach (var database in databases)
            {
                await database.DisposeAsync();
            }
        }
    }

    [Test]
    [RequiresDatabase(DatabaseProvider.SqlServer)]
    public async Task Every_text_on_SQL_Server_is_nvarchar_and_compares_by_code_point()
    {
        // The parameters are nvarchar: compared with a varchar column, an index is scanned and locked as a whole, and
        // builds of different packages deadlock.
        await using var scratch = await ScratchDatabase.CreateMigratedAsync(DatabaseProvider.SqlServer);
        await using var database = scratch.Open();
        await using var command = database.DataSource.CreateCommand(
            """
            select string_agg(concat(table_name, '.', column_name), ' ') from information_schema.columns
            where data_type in ('varchar', 'char', 'text') or (data_type = 'nvarchar' and character_maximum_length <> -1 and collation_name <> 'Latin1_General_100_BIN2')
            """);

        (await command.ExecuteScalarAsync()).Should().Be(DBNull.Value);
    }
}
