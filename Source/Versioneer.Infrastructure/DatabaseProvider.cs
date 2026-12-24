// --------------------------------------------------------------------------------------------------------------------
// <copyright file="DatabaseProvider.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure;

/// <summary>The databases the server runs on (ADR 0026).</summary>
public enum DatabaseProvider
{
    /// <summary>PostgreSQL 16 or later, the default.</summary>
    Postgres,

    /// <summary>SQL Server 2019 or later, or Azure SQL Database.</summary>
    SqlServer,
}
