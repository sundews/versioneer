// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AuditLog.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Accounts;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

/// <summary>
/// The append-only audit log (plan §5.1, §7.4). Events are written in the same transaction as the change they
/// describe; a trigger rejects updates and deletes.
/// </summary>
public sealed class AuditLog
{
    private readonly NpgsqlDataSource dataSource;

    /// <summary>Initializes a new instance of the <see cref="AuditLog"/> class.</summary>
    /// <param name="dataSource">The data source.</param>
    public AuditLog(NpgsqlDataSource dataSource)
    {
        this.dataSource = dataSource;
    }

    /// <summary>Builds a details object from name/value pairs; <c>null</c> values are left out.</summary>
    /// <param name="values">The values.</param>
    /// <returns>The JSON object.</returns>
    public static string Details(params (string Name, string? Value)[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in values)
            {
                if (value != null)
                {
                    writer.WriteString(name, value);
                }
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Lists events, newest first.</summary>
    /// <param name="target">Only events for this target, or <c>null</c> for all.</param>
    /// <param name="limit">The maximum number of events.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The events.</returns>
    public async Task<IReadOnlyList<AuditEvent>> ListAsync(string? target, int limit, CancellationToken cancellationToken)
    {
        await using var command = this.dataSource.CreateCommand(
            "select id, at, actor, action, target, details from audit_events where ($1::text is null or target = $1) order by id desc limit $2");
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)target ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter { Value = Math.Clamp(limit, 1, 1000) });
        var events = new List<AuditEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            events.Add(new AuditEvent(
                reader.GetInt64(0),
                reader.GetDateTime(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        }

        return events;
    }

    /// <summary>Appends an event inside a transaction.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="transaction">The transaction.</param>
    /// <param name="actor">Who did it.</param>
    /// <param name="action">What was done.</param>
    /// <param name="target">What it was done to.</param>
    /// <param name="details">Details as a JSON object, or <c>null</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    internal static async Task AppendAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string actor,
        string action,
        string target,
        string? details,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "insert into audit_events (actor, action, target, details) values ($1, $2, $3, $4)",
            connection,
            transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = actor });
        command.Parameters.Add(new NpgsqlParameter { Value = action });
        command.Parameters.Add(new NpgsqlParameter { Value = target });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)details ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
