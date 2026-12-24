// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TestDatabase.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.Testing;

using System;
using System.Collections.Concurrent;
using System.IO;
using Versioneer.Infrastructure;

/// <summary>
/// Finds the database servers for the tests, per provider: the environment variable <c>VERSIONEER_TEST_POSTGRES</c> or
/// <c>VERSIONEER_TEST_SQLSERVER</c> (CI), or <c>.local/test-postgres.connstring</c> or
/// <c>.local/test-sqlserver.connstring</c> in the repository (a developer machine). Tests create and drop their own
/// databases there. The store tests run on every provider that is configured; the server tests run on one,
/// <c>VERSIONEER_TEST_PROVIDER</c> (<c>postgres</c> if it isn't set).
/// </summary>
public static class TestDatabase
{
    public const string ProviderVariable = "VERSIONEER_TEST_PROVIDER";

    private static readonly ConcurrentDictionary<DatabaseProvider, string?> AdminConnectionStrings = new();

    /// <summary>Gets the provider of the tests that run on one.</summary>
    public static DatabaseProvider Provider { get; } = Environment.GetEnvironmentVariable(ProviderVariable) switch
    {
        null or "" or "postgres" => DatabaseProvider.Postgres,
        "sqlserver" => DatabaseProvider.SqlServer,
        var other => throw new InvalidOperationException($"{ProviderVariable}: '{other}' isn't a provider. Use postgres or sqlserver."),
    };

    /// <summary>Finds out whether a database server is configured.</summary>
    /// <param name="provider">The provider, or <c>null</c> for <see cref="Provider"/>.</param>
    public static bool IsConfigured(DatabaseProvider? provider = null) => AdminConnectionString(provider ?? Provider) != null;

    /// <summary>Gets the connection string of a login that may create databases, or <c>null</c> if none is configured.</summary>
    public static string? AdminConnectionString(DatabaseProvider provider) => AdminConnectionStrings.GetOrAdd(provider, FindAdminConnectionString);

    public static string SkipReason(DatabaseProvider provider) => $"No test database configured. Set {Variable(provider)} or create .local/{FileName(provider)}.";

    private static string Variable(DatabaseProvider provider) => provider == DatabaseProvider.SqlServer ? "VERSIONEER_TEST_SQLSERVER" : "VERSIONEER_TEST_POSTGRES";

    private static string FileName(DatabaseProvider provider) => provider == DatabaseProvider.SqlServer ? "test-sqlserver.connstring" : "test-postgres.connstring";

    private static string? FindAdminConnectionString(DatabaseProvider provider)
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(Variable(provider));
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return fromEnvironment.Trim();
        }

        // The file is in .local/ at the repository root, above Source/.
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            var file = Path.Combine(directory.FullName, ".local", FileName(provider));
            if (File.Exists(file))
            {
                return File.ReadAllText(file).Trim();
            }
        }

        return null;
    }
}
