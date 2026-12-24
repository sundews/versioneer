// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AzureSqlFixture.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

/// <summary>SQL Server with the setting that differs on Azure SQL Database: readers see the last committed rows.</summary>
public sealed class AzureSqlFixture() : MigratedDatabaseFixture(DatabaseProvider.SqlServer, snapshot: true);
