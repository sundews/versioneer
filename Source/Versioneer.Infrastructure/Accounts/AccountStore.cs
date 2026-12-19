// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AccountStore.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Accounts;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using Versioneer.Domain.Management;
using Versioneer.Domain.Names;
using Versioneer.Domain.Versioning;

/// <summary>
/// Accounts, name claims (plan §6) and deploy keys (§7.2) in PostgreSQL. Claims are created and checked under a
/// transaction-level advisory lock, so two instances can't create overlapping claims at the same moment (§12.1).
/// </summary>
public sealed partial class AccountStore
{
    // Arbitrary, fixed key for pg_advisory_xact_lock: "claims".
    private const long ClaimsLockKey = 0x636C61696D73;

    private readonly NpgsqlDataSource dataSource;
    private readonly ProtectedNameList protectedNames;

    /// <summary>Initializes a new instance of the <see cref="AccountStore"/> class.</summary>
    /// <param name="dataSource">The data source.</param>
    /// <param name="protectedNames">The protected names.</param>
    public AccountStore(NpgsqlDataSource dataSource, ProtectedNameList protectedNames)
    {
        this.dataSource = dataSource;
        this.protectedNames = protectedNames;
    }

    /// <summary>Creates an account.</summary>
    /// <param name="name">The name: letters, digits and hyphens, up to 39 characters, unique ignoring case.</param>
    /// <param name="kind"><c>user</c> or <c>organization</c>.</param>
    /// <param name="actor">Who asked.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The account.</returns>
    /// <exception cref="ManagementException">The name is invalid or taken.</exception>
    public async Task<AccountRecord> CreateAccountAsync(string name, string kind, string actor, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(name) || !AccountName().IsMatch(name))
        {
            throw new ManagementException(ManagementError.InvalidRequest, "An account name has 1–39 letters, digits or hyphens, and doesn't start with a hyphen.");
        }

        if (kind is not ("user" or "organization"))
        {
            throw new ManagementException(ManagementError.InvalidRequest, "'kind' must be user or organization.");
        }

        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(
            connection,
            transaction,
            "insert into accounts (name, normalized_name, kind) values ($1, $2, $3) on conflict (normalized_name) do nothing returning id, created_at",
            name,
            name.ToLowerInvariant(),
            kind);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new ManagementException(ManagementError.AccountExists, $"An account named '{name}' exists.");
            }

            var account = new AccountRecord(reader.GetInt64(0), name, kind, reader.GetDateTime(1));
            await reader.CloseAsync().ConfigureAwait(false);
            await AuditLog.AppendAsync(connection, transaction, actor, "account.created", name, AuditLog.Details(("kind", kind)), cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return account;
        }
    }

    /// <summary>Finds an account by name, ignoring case.</summary>
    /// <param name="name">The name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The account, or <c>null</c>.</returns>
    public async Task<AccountRecord?> FindAccountAsync(string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        await using var command = this.dataSource.CreateCommand("select id, name, kind, created_at from accounts where normalized_name = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = name.ToLowerInvariant() });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new AccountRecord(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetDateTime(3))
            : null;
    }

    /// <summary>Gets an account by name.</summary>
    /// <param name="name">The name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The account.</returns>
    /// <exception cref="ManagementException">It doesn't exist.</exception>
    public async Task<AccountRecord> GetAccountAsync(string name, CancellationToken cancellationToken) =>
        await this.FindAccountAsync(name, cancellationToken).ConfigureAwait(false)
        ?? throw new ManagementException(ManagementError.AccountNotFound, $"There is no account named '{name}'.");

    /// <summary>Lists the accounts.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The accounts, by name.</returns>
    public async Task<IReadOnlyList<AccountRecord>> ListAccountsAsync(CancellationToken cancellationToken)
    {
        await using var command = this.dataSource.CreateCommand("select id, name, kind, created_at from accounts order by normalized_name");
        var accounts = new List<AccountRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            accounts.Add(new AccountRecord(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetDateTime(3)));
        }

        return accounts;
    }

    /// <summary>Claims a pattern for an account (plan §6.2). If the account already has a claim covering it, that claim is returned.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="pattern">The pattern.</param>
    /// <param name="defaultScheme">The default scheme for new packages under the claim.</param>
    /// <param name="allowProtected">Whether an admin allows overlapping a protected name.</param>
    /// <param name="actor">Who asked.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The claim.</returns>
    /// <exception cref="ManagementException">The pattern overlaps another account's claim or a protected name.</exception>
    public async Task<ClaimRecord> AddClaimAsync(long accountId, ClaimPattern pattern, VersioningScheme? defaultScheme, bool allowProtected, string actor, CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockClaimsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var claim = await this.EnsureClaimAsync(connection, transaction, accountId, pattern, defaultScheme, allowProtected, actor, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return claim;
    }

    /// <summary>Lists an account's claims.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The claims.</returns>
    public async Task<IReadOnlyList<ClaimRecord>> ListClaimsAsync(long accountId, CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadClaimsAsync(connection, null, "where account_id = $1", [accountId], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sets or clears a claim's default scheme.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="claimId">The claim.</param>
    /// <param name="scheme">The scheme, or <c>null</c> to clear it.</param>
    /// <param name="actor">Who asked.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The updated claim.</returns>
    /// <exception cref="ManagementException">The claim doesn't exist in the account.</exception>
    public async Task<ClaimRecord> SetDefaultSchemeAsync(long accountId, long claimId, VersioningScheme? scheme, string actor, CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var command = Sql.Command(connection, transaction, "update claims set default_scheme = $3 where id = $2 and account_id = $1", accountId, claimId, scheme?.Name))
        {
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                throw new ManagementException(ManagementError.ClaimNotFound, $"The account has no claim {claimId}.");
            }
        }

        var claim = (await ReadClaimsAsync(connection, transaction, "where id = $1", [claimId], cancellationToken).ConfigureAwait(false))[0];
        await AuditLog.AppendAsync(connection, transaction, actor, "claim.default-scheme", claim.Pattern.ToString(), AuditLog.Details(("scheme", scheme?.Name)), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return claim;
    }

    /// <summary>Creates a deploy key and claims its patterns for the account (plan §6.1).</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="key">The key to create.</param>
    /// <param name="allowProtected">Whether an admin allows its patterns to overlap protected names.</param>
    /// <param name="actor">Who asked.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The created key.</returns>
    /// <exception cref="ManagementException">A pattern can't be claimed, or the name is taken.</exception>
    public async Task<DeployKeyRecord> CreateDeployKeyAsync(long accountId, NewDeployKey key, bool allowProtected, string actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockClaimsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        foreach (var pattern in key.Patterns)
        {
            await this.EnsureClaimAsync(connection, transaction, accountId, pattern, null, allowProtected, actor, cancellationToken).ConfigureAwait(false);
        }

        var id = "dk_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        await using (var command = Sql.Command(
            connection,
            transaction,
            """
            insert into deploy_keys (id, account_id, name, public_key, patterns, allow_stable, allow_prerelease, allowed_networks, expires_at)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9)
            on conflict (account_id, name) do nothing
            """,
            id,
            accountId,
            key.Name,
            key.PublicKey,
            key.Patterns.Select(x => x.ToString()).ToArray(),
            key.AllowStable,
            key.AllowPrerelease,
            key.AllowedNetworks?.ToArray(),
            key.ExpiresAt))
        {
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                throw new ManagementException(ManagementError.DeployKeyExists, $"The account has a deploy key named '{key.Name}'.");
            }
        }

        await AuditLog.AppendAsync(
            connection,
            transaction,
            actor,
            "deploy-key.created",
            id,
            AuditLog.Details(("name", key.Name), ("patterns", string.Join(' ', key.Patterns)), ("expiresAt", key.ExpiresAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture))),
            cancellationToken).ConfigureAwait(false);
        var created = await ReadDeployKeyAsync(connection, transaction, id, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return created!;
    }

    /// <summary>Gets a deploy key.</summary>
    /// <param name="id">The key ID.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The key, or <c>null</c>.</returns>
    public async Task<DeployKeyRecord?> FindDeployKeyAsync(string id, CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadDeployKeyAsync(connection, null, id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists an account's deploy keys, including revoked and expired ones.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The keys.</returns>
    public async Task<IReadOnlyList<DeployKeyRecord>> ListDeployKeysAsync(long accountId, CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadDeployKeysAsync(connection, null, "where k.account_id = $1 order by k.created_at", [accountId], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Revokes a deploy key. Tokens already issued for it stay valid until they expire (at most 15 minutes).</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="id">The key ID.</param>
    /// <param name="actor">Who asked.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    /// <exception cref="ManagementException">The key doesn't exist in the account.</exception>
    public async Task RevokeDeployKeyAsync(long accountId, string id, string actor, CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var command = Sql.Command(
            connection,
            transaction,
            "update deploy_keys set revoked_at = coalesce(revoked_at, clock_timestamp()) where id = $2 and account_id = $1",
            accountId,
            id))
        {
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                throw new ManagementException(ManagementError.DeployKeyNotFound, $"The account has no deploy key {id}.");
            }
        }

        await AuditLog.AppendAsync(connection, transaction, actor, "deploy-key.revoked", id, null, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Records that a token was issued for a deploy key.</summary>
    /// <param name="id">The key ID.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task TouchDeployKeyAsync(string id, CancellationToken cancellationToken)
    {
        await using var command = this.dataSource.CreateCommand("update deploy_keys set last_used_at = clock_timestamp() where id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Accepts a client assertion's <c>jti</c> once (RFC 7523 replay protection, plan §12.1). Expired entries are
    /// deleted on the way.
    /// </summary>
    /// <param name="issuer">The assertion's issuer (the key ID).</param>
    /// <param name="jti">The assertion's ID.</param>
    /// <param name="expiresAt">When the assertion expires.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><c>true</c> the first time; <c>false</c> for a replay.</returns>
    public async Task<bool> UseAssertionAsync(string issuer, string jti, DateTime expiresAt, CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (var cleanup = Sql.Command(connection, null, "delete from used_assertions where expires_at < clock_timestamp() - interval '5 minutes'"))
        {
            await cleanup.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var command = Sql.Command(
            connection,
            null,
            "insert into used_assertions (issuer, jti, expires_at) values ($1, $2, $3) on conflict do nothing",
            issuer,
            jti,
            expiresAt);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    private static async Task LockClaimsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(connection, transaction, $"select pg_advisory_xact_lock({ClaimsLockKey})");
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ClaimRecord>> ReadClaimsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string where,
        object?[] parameters,
        CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(
            connection,
            transaction,
            $"select id, account_id, ecosystem, pattern, default_scheme, protected_override, created_at from claims {where} order by id",
            parameters);
        var claims = new List<ClaimRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!ClaimPattern.TryCreate(reader.GetString(2), reader.GetString(3), out var pattern, out var error))
            {
                throw new InvalidOperationException($"Invalid claim {reader.GetInt64(0)} in the database: {error}");
            }

            claims.Add(new ClaimRecord(
                reader.GetInt64(0),
                reader.GetInt64(1),
                pattern,
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetBoolean(5),
                reader.GetDateTime(6)));
        }

        return claims;
    }

    private static async Task<DeployKeyRecord?> ReadDeployKeyAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string id, CancellationToken cancellationToken) =>
        await ReadDeployKeysAsync(connection, transaction, "where k.id = $1", [id], cancellationToken).ConfigureAwait(false) is [var key, ..] ? key : null;

    private static async Task<IReadOnlyList<DeployKeyRecord>> ReadDeployKeysAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string where,
        object?[] parameters,
        CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(
            connection,
            transaction,
            $"""
            select k.id, k.account_id, a.name, k.name, k.public_key, k.patterns, k.allow_stable, k.allow_prerelease,
                   k.allowed_networks, k.expires_at, k.created_at, k.revoked_at, k.last_used_at
            from deploy_keys k join accounts a on a.id = k.account_id
            {where}
            """,
            parameters);
        var keys = new List<DeployKeyRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            keys.Add(new DeployKeyRecord(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetFieldValue<string[]>(5),
                reader.GetBoolean(6),
                reader.GetBoolean(7),
                reader.IsDBNull(8) ? null : reader.GetFieldValue<string[]>(8),
                reader.GetDateTime(9),
                reader.GetDateTime(10),
                reader.IsDBNull(11) ? null : reader.GetDateTime(11),
                reader.IsDBNull(12) ? null : reader.GetDateTime(12)));
        }

        return keys;
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9-]{0,38}$", RegexOptions.CultureInvariant)]
    private static partial Regex AccountName();

    private async Task<ClaimRecord> EnsureClaimAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long accountId,
        ClaimPattern pattern,
        VersioningScheme? defaultScheme,
        bool allowProtected,
        string actor,
        CancellationToken cancellationToken)
    {
        var candidates = await ReadClaimsAsync(
            connection,
            transaction,
            "where ecosystem = $1 or ecosystem = '*' or $1 = '*'",
            [pattern.Ecosystem],
            cancellationToken).ConfigureAwait(false);
        var own = candidates.FirstOrDefault(x => x.AccountId == accountId && x.Pattern.Covers(pattern));
        if (own != null)
        {
            return own;
        }

        if (candidates.FirstOrDefault(x => x.AccountId != accountId && x.Pattern.Overlaps(pattern)) is { } conflict)
        {
            throw new ManagementException(ManagementError.ClaimConflict, $"{pattern} overlaps {conflict.Pattern}, which another account has claimed.");
        }

        var isProtected = this.protectedNames.FindOverlap(pattern);
        if (isProtected is { } overlap && !allowProtected)
        {
            throw new ManagementException(
                ManagementError.ProtectedName,
                $"{pattern} overlaps the protected name {overlap.Pattern} ({overlap.Entry.Name}). It needs a verified domain or GitHub organization (plan §6.3).");
        }

        await using var command = Sql.Command(
            connection,
            transaction,
            """
            insert into claims (account_id, ecosystem, pattern, normalized_pattern, is_prefix, default_scheme, protected_override)
            values ($1, $2, $3, $4, $5, $6, $7) returning id, created_at
            """,
            accountId,
            pattern.Ecosystem,
            pattern.Pattern,
            pattern.NormalizedPattern,
            pattern.IsPrefix,
            defaultScheme?.Name,
            isProtected != null);
        long id;
        DateTime createdAt;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            id = reader.GetInt64(0);
            createdAt = reader.GetDateTime(1);
        }

        await AuditLog.AppendAsync(
            connection,
            transaction,
            actor,
            "claim.created",
            pattern.ToString(),
            AuditLog.Details(("defaultScheme", defaultScheme?.Name), ("protectedOverride", isProtected != null ? isProtected.Value.Entry.Name : null)),
            cancellationToken).ConfigureAwait(false);
        return new ClaimRecord(id, accountId, pattern, defaultScheme?.Name, isProtected != null, createdAt);
    }
}
