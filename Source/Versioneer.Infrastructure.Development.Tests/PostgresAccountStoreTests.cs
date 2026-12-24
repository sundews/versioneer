// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PostgresAccountStoreTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

using TUnit.Core;
using Versioneer.Development.Testing;

/// <summary>The account store on PostgreSQL.</summary>
[InheritsTests]
[RequiresDatabase(DatabaseProvider.Postgres)]
[ClassDataSource<PostgresFixture>(Shared = SharedType.PerClass)]
public sealed class PostgresAccountStoreTests(PostgresFixture fixture) : AccountStoreTests(fixture);
