// --------------------------------------------------------------------------------------------------------------------
// <copyright file="SqlServerFixture.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

public sealed class SqlServerFixture() : MigratedDatabaseFixture(DatabaseProvider.SqlServer);
