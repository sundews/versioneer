// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersioneerDatabase.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure;

using System;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The server's database: connections, and what differs between the providers. The stores are written once, in SQL both
/// understand with the parameters <c>$1</c>, <c>$2</c>, …; the statements that can't be are in <see cref="Statements"/>.
/// </summary>
public abstract class VersioneerDatabase : IAsyncDisposable
{
    private protected VersioneerDatabase(DatabaseProvider provider, DbDataSource dataSource, SqlStatements statements)
    {
        this.Provider = provider;
        this.DataSource = dataSource;
        this.Statements = statements;
    }

    /// <summary>Gets the provider.</summary>
    public DatabaseProvider Provider { get; }

    /// <summary>Gets the data source.</summary>
    public DbDataSource DataSource { get; }

    /// <summary>Gets the statements written for the provider.</summary>
    internal SqlStatements Statements { get; }

    /// <summary>Creates the database of a connection string. Nothing is opened.</summary>
    /// <param name="provider">The provider.</param>
    /// <param name="connectionString">The connection string, in the provider's form.</param>
    /// <returns>The database.</returns>
    public static VersioneerDatabase Create(DatabaseProvider provider, string connectionString) => provider switch
    {
        DatabaseProvider.Postgres => new PostgresDatabase(connectionString),
        DatabaseProvider.SqlServer => new SqlServerDatabase(connectionString),
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null),
    };

    /// <summary>Asks the database for an answer.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task PingAsync(CancellationToken cancellationToken)
    {
        await using var command = this.DataSource.CreateCommand("select 1");
        await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Finds out whether an error may go away by itself: the database is starting, waking up or unreachable for a moment.</summary>
    /// <param name="exception">The error.</param>
    /// <returns><c>true</c> if trying again makes sense.</returns>
    public abstract bool IsTransient(DbException exception);

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await this.DataSource.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    /// <summary>Starts a transaction. Every statement sees what was committed before it (read committed).</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The transaction.</returns>
    internal static ValueTask<DbTransaction> BeginAsync(DbConnection connection, CancellationToken cancellationToken) =>
        connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

    /// <summary>Creates a command.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="transaction">The transaction, or <c>null</c>.</param>
    /// <param name="sql">The SQL, with the parameters <c>$1</c>, <c>$2</c>, ….</param>
    /// <param name="parameters">The parameters; <c>null</c> becomes SQL null.</param>
    /// <returns>The command.</returns>
    internal DbCommand Command(DbConnection connection, DbTransaction? transaction, string sql, params object?[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
#pragma warning disable CA2100 // The SQL is the stores' own; values are parameters.
        command.CommandText = this.Text(sql);
#pragma warning restore CA2100
        for (var index = 0; index < parameters.Length; index++)
        {
            command.Parameters.Add(this.Parameter(index + 1, parameters[index]));
        }

        return command;
    }

    /// <summary>Takes a lock of the database that the end of the transaction releases; other transactions wait for it.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="transaction">The transaction.</param>
    /// <param name="name">The lock.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    internal abstract Task LockAsync(DbConnection connection, DbTransaction transaction, DatabaseLock name, CancellationToken cancellationToken);

    /// <summary>Reads a list of strings, as a parameter of type <c>string[]</c> wrote it.</summary>
    /// <param name="reader">The reader.</param>
    /// <param name="ordinal">The column.</param>
    /// <returns>The strings, or <c>null</c>.</returns>
    internal abstract string[]? ReadStrings(DbDataReader reader, int ordinal);

    /// <summary>Splits a migration into the statements that are run on their own.</summary>
    /// <param name="sql">The migration.</param>
    /// <returns>The parts.</returns>
    internal virtual string[] Batches(string sql) => [sql];

    private protected virtual string Text(string sql) => sql;

    private protected abstract DbParameter Parameter(int number, object? value);
}
