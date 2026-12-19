// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedCredentialStore.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Feeds;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using Versioneer.Domain.Management;
using Versioneer.Infrastructure.Accounts;

/// <summary>
/// The credentials of internal feeds (ADR 0018), one per URL prefix. The store keeps encrypted secrets only: the server
/// encrypts and decrypts them; the audit log records the prefix, scheme and user name, never the secret.
/// </summary>
public sealed class FeedCredentialStore
{
    private const string Columns = "id, prefix, scheme, username, secret, key_id, created_at, updated_at, last_used_at";

    private readonly NpgsqlDataSource dataSource;

    /// <summary>Initializes a new instance of the <see cref="FeedCredentialStore"/> class.</summary>
    /// <param name="dataSource">The data source.</param>
    public FeedCredentialStore(NpgsqlDataSource dataSource)
    {
        this.dataSource = dataSource;
    }

    /// <summary>Lists the credentials, by prefix.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The credentials, with their secrets encrypted.</returns>
    public async Task<IReadOnlyList<StoredFeedCredential>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(connection, null, $"select {Columns} from feed_credentials order by prefix");
        return await ReadAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds the credential for a prefix, or replaces the one it has.</summary>
    /// <param name="credential">The credential: a canonical prefix, the scheme, the user name for <c>basic</c>, the encrypted secret and its key's ID.</param>
    /// <param name="actor">Who asked.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The credential as stored.</returns>
    public async Task<StoredFeedCredential> SetAsync(NewFeedCredential credential, string actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(actor);
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        StoredFeedCredential stored;
        await using (var command = Sql.Command(
            connection,
            transaction,
            $"""
            insert into feed_credentials (prefix, scheme, username, secret, key_id)
            values ($1, $2, $3, $4, $5)
            on conflict (prefix) do update set scheme = excluded.scheme, username = excluded.username, secret = excluded.secret,
                key_id = excluded.key_id, updated_at = clock_timestamp()
            returning {Columns}
            """,
            credential.Prefix,
            credential.Scheme,
            credential.Username,
            credential.Secret.ToArray(),
            credential.KeyId))
        {
            stored = (await ReadAsync(command, cancellationToken).ConfigureAwait(false)).Single();
        }

        await AuditLog.AppendAsync(connection, transaction, actor, "feed-credential.set", stored.Prefix, Details(stored), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return stored;
    }

    /// <summary>Removes a credential.</summary>
    /// <param name="id">The credential's ID.</param>
    /// <param name="actor">Who asked.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The credential that was removed.</returns>
    /// <exception cref="ManagementException">There is no such credential (<see cref="ManagementError.FeedCredentialNotFound"/>).</exception>
    public async Task<StoredFeedCredential> DeleteAsync(long id, string actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        StoredFeedCredential removed;
        await using (var command = Sql.Command(connection, transaction, $"delete from feed_credentials where id = $1 returning {Columns}", id))
        {
            removed = (await ReadAsync(command, cancellationToken).ConfigureAwait(false)).SingleOrDefault()
                ?? throw new ManagementException(ManagementError.FeedCredentialNotFound, $"There is no feed credential {id}.");
        }

        await AuditLog.AppendAsync(connection, transaction, actor, "feed-credential.removed", removed.Prefix, Details(removed), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return removed;
    }

    /// <summary>Records that credentials were used, now. Not audited: it says nothing about who changed what.</summary>
    /// <param name="ids">The credentials' IDs.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task MarkUsedAsync(IReadOnlyCollection<long> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
        {
            return;
        }

        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(connection, null, "update feed_credentials set last_used_at = clock_timestamp() where id = any($1)", ids.ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string Details(StoredFeedCredential credential) =>
        AuditLog.Details(("scheme", credential.Scheme), ("username", credential.Username));

    private static async Task<List<StoredFeedCredential>> ReadAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var credentials = new List<StoredFeedCredential>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            credentials.Add(new StoredFeedCredential(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetFieldValue<byte[]>(4),
                reader.GetString(5),
                reader.GetDateTime(6),
                reader.GetDateTime(7),
                reader.IsDBNull(8) ? null : reader.GetDateTime(8)));
        }

        return credentials;
    }
}

/// <summary>A feed credential to store.</summary>
/// <param name="Prefix">The canonical URL prefix.</param>
/// <param name="Scheme"><c>basic</c>, <c>bearer</c> or <c>token</c>.</param>
/// <param name="Username">The user name, for <c>basic</c> only.</param>
/// <param name="Secret">The encrypted secret: nonce, ciphertext and tag.</param>
/// <param name="KeyId">The ID of the key it was encrypted with.</param>
public sealed record NewFeedCredential(string Prefix, string Scheme, string? Username, ReadOnlyMemory<byte> Secret, string KeyId)
{
    /// <inheritdoc/>
    public override string ToString() => $"{this.Prefix} ({this.Scheme})";
}

/// <summary>A stored feed credential, its secret encrypted.</summary>
/// <param name="Id">The ID.</param>
/// <param name="Prefix">The canonical URL prefix.</param>
/// <param name="Scheme"><c>basic</c>, <c>bearer</c> or <c>token</c>.</param>
/// <param name="Username">The user name, for <c>basic</c>.</param>
/// <param name="Secret">The encrypted secret: nonce, ciphertext and tag.</param>
/// <param name="KeyId">The ID of the key it was encrypted with.</param>
/// <param name="CreatedAt">When it was added.</param>
/// <param name="UpdatedAt">When it was last replaced.</param>
/// <param name="LastUsedAt">When it was last sent, as far as the server recorded it, or <c>null</c>.</param>
public sealed record StoredFeedCredential(
    long Id,
    string Prefix,
    string Scheme,
    string? Username,
    ReadOnlyMemory<byte> Secret,
    string KeyId,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? LastUsedAt)
{
    /// <inheritdoc/>
    public override string ToString() => $"{this.Id}: {this.Prefix} ({this.Scheme})";
}
