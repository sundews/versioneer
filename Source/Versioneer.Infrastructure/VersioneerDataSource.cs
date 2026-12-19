// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersioneerDataSource.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure;

using Npgsql;

/// <summary>Creates the Npgsql data source. The slim builder keeps Native AOT binaries small and warning-free.</summary>
public static class VersioneerDataSource
{
    /// <summary>Creates a data source.</summary>
    /// <param name="connectionString">The connection string.</param>
    /// <returns>The data source.</returns>
    public static NpgsqlDataSource Create(string connectionString)
    {
        var builder = new NpgsqlSlimDataSourceBuilder(connectionString);
        builder.EnableArrays();
        return builder.Build();
    }
}
