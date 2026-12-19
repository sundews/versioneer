// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Sql.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure;

using System;
using Npgsql;

/// <summary>Creates commands with positional parameters (<c>$1</c>, <c>$2</c>, …).</summary>
internal static class Sql
{
    /// <summary>Creates a command.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="transaction">The transaction, or <c>null</c>.</param>
    /// <param name="sql">The SQL.</param>
    /// <param name="parameters">The parameters; <c>null</c> becomes SQL null.</param>
    /// <returns>The command.</returns>
    public static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, params object?[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = parameter ?? DBNull.Value });
        }

        return command;
    }
}
