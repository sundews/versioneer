// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TestDatabase.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.Testing;

using System;
using System.IO;

/// <summary>
/// Finds the PostgreSQL server for database tests: the <c>VERSIONEER_TEST_POSTGRES</c> environment variable (CI), or
/// <c>.local/test-postgres.connstring</c> in the repository (a developer machine). Tests create and drop their own
/// databases on it.
/// </summary>
public static class TestDatabase
{
    public const string EnvironmentVariable = "VERSIONEER_TEST_POSTGRES";

    private static readonly Lazy<string?> AdminConnectionStringValue = new(FindAdminConnectionString);

    /// <summary>Gets the connection string of a role that may create databases, or <c>null</c> if none is configured.</summary>
    public static string? AdminConnectionString => AdminConnectionStringValue.Value;

    public static string SkipReason =>
        $"No test PostgreSQL configured. Set {EnvironmentVariable} or create .local/test-postgres.connstring.";

    private static string? FindAdminConnectionString()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return fromEnvironment.Trim();
        }

        // The file is in .local/ at the repository root, above Source/.
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            var file = Path.Combine(directory.FullName, ".local", "test-postgres.connstring");
            if (File.Exists(file))
            {
                return File.ReadAllText(file).Trim();
            }
        }

        return null;
    }
}
