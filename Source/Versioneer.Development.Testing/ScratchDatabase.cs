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
using Microsoft.Data.SqlClient;
using Npgsql;
using Versioneer.Infrastructure;

/// <summary>A throwaway database on a test database server, dropped on dispose.</summary>
public sealed class ScratchDatabase : IAsyncDisposable
{
    /// <summary>The largest connection pool of a data source on a scratch database.</summary>
    public const int MaxPoolSize = 5;

    private ScratchDatabase(DatabaseProvider provider, string name, string connectionString)
    {
        this.Provider = provider;
        this.Name = name;
        this.ConnectionString = connectionString;
    }

    public DatabaseProvider Provider { get; }

    public string Name { get; }

    public string ConnectionString { get; }

    /// <summary>Creates an empty database.</summary>
    /// <param name="provider">The provider, or <c>null</c> for <see cref="TestDatabase.Provider"/>.</param>
    /// <param name="snapshot">Whether readers on SQL Server see the last committed rows instead of waiting for writers, as they do by default on Azure SQL Database but not on a SQL Server.</param>
    public static async Task<ScratchDatabase> CreateAsync(DatabaseProvider? provider = null, bool snapshot = true)
    {
        var chosen = provider ?? TestDatabase.Provider;
        var admin = TestDatabase.AdminConnectionString(chosen) ?? throw new InvalidOperationException(TestDatabase.SkipReason(chosen));
        var name = "versioneer_test_" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..16];
        await ExecuteAsync(chosen, admin, $"create database {name}");
        if (chosen == DatabaseProvider.SqlServer && snapshot)
        {
            await ExecuteAsync(chosen, admin, $"alter database {name} set read_committed_snapshot on");
        }

        // A small pool per data source, so tests running in parallel stay below PostgreSQL's connection limit
        // (max_connections, 100 by default). Requests beyond it wait for a connection.
        var connectionString = chosen == DatabaseProvider.SqlServer
            ? new SqlConnectionStringBuilder(admin) { InitialCatalog = name, MaxPoolSize = MaxPoolSize }.ConnectionString
            : new NpgsqlConnectionStringBuilder(admin) { Database = name, MaxPoolSize = MaxPoolSize }.ConnectionString;
        return new ScratchDatabase(chosen, name, connectionString);
    }

    /// <summary>Creates a database with all migrations applied.</summary>
    /// <param name="provider">The provider, or <c>null</c> for <see cref="TestDatabase.Provider"/>.</param>
    /// <param name="snapshot">As for <see cref="CreateAsync"/>.</param>
    public static async Task<ScratchDatabase> CreateMigratedAsync(DatabaseProvider? provider = null, bool snapshot = true)
    {
        var scratch = await CreateAsync(provider, snapshot);
        await using var database = scratch.Open();
        await MigrationRunner.MigrateAsync(database, CancellationToken.None);
        return scratch;
    }

    public VersioneerDatabase Open() => VersioneerDatabase.Create(this.Provider, this.ConnectionString);

    /// <summary>Closes the database to new connections, as when its server is down, or opens it again.</summary>
    public Task SetAvailableAsync(bool available)
    {
        var sql = this.Provider == DatabaseProvider.SqlServer
            ? $"alter database {this.Name} set {(available ? "online" : "offline with rollback immediate")}"
            : $"alter database {this.Name} allow_connections {(available ? "true" : "false")}";
        return ExecuteAsync(this.Provider, TestDatabase.AdminConnectionString(this.Provider)!, sql);
    }

    public async ValueTask DisposeAsync()
    {
        var admin = TestDatabase.AdminConnectionString(this.Provider)!;
        if (this.Provider == DatabaseProvider.SqlServer)
        {
            await using (var connection = new SqlConnection(this.ConnectionString))
            {
                SqlConnection.ClearPool(connection);
            }

            await ExecuteAsync(this.Provider, admin, $"alter database {this.Name} set single_user with rollback immediate; drop database {this.Name}");
            return;
        }

        NpgsqlConnection.ClearAllPools();
        await ExecuteAsync(this.Provider, admin, $"drop database if exists {this.Name} with (force)");
    }

    private static async Task ExecuteAsync(DatabaseProvider provider, string connectionString, string sql)
    {
        await using var database = VersioneerDatabase.Create(provider, connectionString);
        await using var command = database.DataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}
