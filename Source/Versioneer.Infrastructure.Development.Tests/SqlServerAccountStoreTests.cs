// --------------------------------------------------------------------------------------------------------------------
// <copyright file="SqlServerAccountStoreTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

using TUnit.Core;
using Versioneer.Development.Testing;

/// <summary>The account store on SQL Server.</summary>
[InheritsTests]
[RequiresDatabase(DatabaseProvider.SqlServer)]
[ClassDataSource<SqlServerFixture>(Shared = SharedType.PerClass)]
public sealed class SqlServerAccountStoreTests(SqlServerFixture fixture) : AccountStoreTests(fixture);
