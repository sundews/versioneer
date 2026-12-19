// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ScratchDatabase.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.Testing;

using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using Versioneer.Infrastructure;

/// <summary>A throwaway database on the test PostgreSQL server, dropped on dispose.</summary>
public sealed class ScratchDatabase : IAsyncDisposable
{
    /// <summary>The largest connection pool of a data source on a scratch database.</summary>
    public const int MaxPoolSize = 5;

    private ScratchDatabase(string name, string connectionString)
    {
        this.Name = name;
        this.ConnectionString = connectionString;
    }

    public string Name { get; }

    public string ConnectionString { get; }

    /// <summary>Creates an empty database.</summary>
    public static async Task<ScratchDatabase> CreateAsync()
    {
        var admin = TestDatabase.AdminConnectionString ?? throw new InvalidOperationException(TestDatabase.SkipReason);
        var name = "versioneer_test_" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..16];
        await using (var dataSource = NpgsqlDataSource.Create(admin))
        await using (var command = dataSource.CreateCommand($"create database {name}"))
        {
            await command.ExecuteNonQueryAsync();
        }

        // A small pool per data source, so tests running in parallel stay below the server's connection limit
        // (max_connections, 100 by default). Requests beyond it wait for a connection.
        var builder = new NpgsqlConnectionStringBuilder(admin) { Database = name, MaxPoolSize = MaxPoolSize };
        return new ScratchDatabase(name, builder.ConnectionString);
    }

    /// <summary>Creates a database with all migrations applied.</summary>
    public static async Task<ScratchDatabase> CreateMigratedAsync()
    {
        var database = await CreateAsync();
        await using var dataSource = VersioneerDataSource.Create(database.ConnectionString);
        await MigrationRunner.MigrateAsync(dataSource, CancellationToken.None);
        return database;
    }

    public NpgsqlDataSource CreateDataSource() => VersioneerDataSource.Create(this.ConnectionString);

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        var admin = TestDatabase.AdminConnectionString!;
        await using var dataSource = NpgsqlDataSource.Create(admin);
        await using var command = dataSource.CreateCommand($"drop database if exists {this.Name} with (force)");
        await command.ExecuteNonQueryAsync();
    }
}
