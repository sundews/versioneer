// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AzureSqlAccountStoreTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

using TUnit.Core;
using Versioneer.Development.Testing;

/// <summary>The account store on SQL Server set up as Azure SQL Database is.</summary>
[InheritsTests]
[RequiresDatabase(DatabaseProvider.SqlServer)]
[ClassDataSource<AzureSqlFixture>(Shared = SharedType.PerClass)]
public sealed class AzureSqlAccountStoreTests(AzureSqlFixture fixture) : AccountStoreTests(fixture);
