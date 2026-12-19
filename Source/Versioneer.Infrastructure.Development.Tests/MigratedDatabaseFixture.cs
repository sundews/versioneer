// --------------------------------------------------------------------------------------------------------------------
// <copyright file="MigratedDatabaseFixture.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

using System;
using System.Threading.Tasks;
using Npgsql;
using TUnit.Core.Interfaces;
using Versioneer.Development.Testing;

/// <summary>
/// A migrated scratch database shared by the tests of one class (<c>[ClassDataSource(Shared = SharedType.PerClass)]</c>).
/// TUnit runs those tests in parallel, so each test uses its own package and account names.
/// </summary>
public sealed class MigratedDatabaseFixture : IAsyncInitializer, IAsyncDisposable
{
    private ScratchDatabase? database;
    private NpgsqlDataSource? dataSource;

    public ScratchDatabase Database => this.database!;

    public NpgsqlDataSource DataSource => this.dataSource!;

    public async Task InitializeAsync()
    {
        if (TestDatabase.AdminConnectionString == null)
        {
            return;
        }

        this.database = await ScratchDatabase.CreateMigratedAsync();
        this.dataSource = this.database.CreateDataSource();
    }

    public async ValueTask DisposeAsync()
    {
        if (this.dataSource != null)
        {
            await this.dataSource.DisposeAsync();
        }

        if (this.database != null)
        {
            await this.database.DisposeAsync();
        }
    }
}
