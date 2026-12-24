// --------------------------------------------------------------------------------------------------------------------
// <copyright file="MigratedDatabaseFixture.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

using System;
using System.Data.Common;
using System.Threading.Tasks;
using TUnit.Core.Interfaces;
using Versioneer.Development.Testing;

/// <summary>
/// A migrated scratch database shared by the tests of one class (<c>[ClassDataSource(Shared = SharedType.PerClass)]</c>).
/// TUnit runs those tests in parallel, so each test uses its own package and account names.
/// </summary>
public abstract class MigratedDatabaseFixture(DatabaseProvider provider, bool snapshot = false) : IAsyncInitializer, IAsyncDisposable
{
    private ScratchDatabase? scratch;
    private VersioneerDatabase? database;

    public ScratchDatabase Scratch => this.scratch!;

    public VersioneerDatabase Database => this.database!;

    public async Task InitializeAsync()
    {
        if (TestDatabase.IsConfigured(provider))
        {
            this.scratch = await ScratchDatabase.CreateMigratedAsync(provider, snapshot);
            this.database = this.scratch.Open();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (this.database != null)
        {
            await this.database.DisposeAsync();
        }

        if (this.scratch != null)
        {
            await this.scratch.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>Runs SQL with the parameters <c>$1</c>, <c>$2</c>, … and reads the first row.</summary>
    public async Task<T> QueryAsync<T>(string sql, Func<DbDataReader, T> read, params object?[] parameters)
    {
        await using var connection = await this.Database.DataSource.OpenConnectionAsync();
        await using var command = this.Database.Command(connection, null, sql, parameters);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? read(reader) : throw new InvalidOperationException("No row: " + sql);
    }

    /// <summary>Runs SQL with the parameters <c>$1</c>, <c>$2</c>, ….</summary>
    public async Task<int> ExecuteAsync(string sql, params object?[] parameters)
    {
        await using var connection = await this.Database.DataSource.OpenConnectionAsync();
        await using var command = this.Database.Command(connection, null, sql, parameters);
        return await command.ExecuteNonQueryAsync();
    }
}
