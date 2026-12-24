// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AccountStore.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Accounts;

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Domain.Management;
using Versioneer.Domain.Names;

/// <summary>
/// Accounts, name claims (plan §6) and trust policies (§7.1). Claims are created and checked under a lock of the
/// database, so two instances can't create overlapping claims at the same moment (§12.1).
/// </summary>
public sealed partial class AccountStore
{
    // The longest pattern and token ID a key of every provider holds.
    private const int MaxPatternLength = 256;
    private const int MaxJtiLength = 200;

    private readonly VersioneerDatabase database;
    private readonly ProtectedNameList protectedNames;

    /// <summary>Initializes a new instance of the <see cref="AccountStore"/> class.</summary>
    /// <param name="database">The database.</param>
    /// <param name="protectedNames">The protected names.</param>
    public AccountStore(VersioneerDatabase database, ProtectedNameList protectedNames)
    {
        this.database = database;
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

        await using var connection = await this.database.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await VersioneerDatabase.BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var command = this.database.Command(
            connection,
            transaction,
            this.database.Statements.InsertAccount,
            name,
            name.ToLowerInvariant(),
            kind);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new ManagementException(ManagementError.AccountExists, $"An account named '{name}' exists.");
            }

            var account = new AccountRecord(reader.GetInt64(0), name, kind, reader.GetUtc(1));
            await reader.CloseAsync().ConfigureAwait(false);
            await AuditLog.AppendAsync(this.database, connection, transaction, actor, "account.created", name, AuditLog.Details(("kind", kind)), cancellationToken).ConfigureAwait(false);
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
        await using var connection = await this.database.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = this.database.Command(connection, null, "select id, name, kind, created_at from accounts where normalized_name = $1", name.ToLowerInvariant());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new AccountRecord(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetUtc(3))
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
        await using var connection = await this.database.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = this.database.Command(connection, null, "select id, name, kind, created_at from accounts order by normalized_name");
        var accounts = new List<AccountRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            accounts.Add(new AccountRecord(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetUtc(3)));
        }

        return accounts;
    }

    /// <summary>Claims a pattern for an account (plan §6.2). If the account already has a claim covering it, that claim is returned.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="pattern">The pattern.</param>
    /// <param name="allowProtected">Whether an admin allows overlapping a protected name.</param>
    /// <param name="actor">Who asked.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The claim.</returns>
    /// <exception cref="ManagementException">The pattern overlaps another account's claim or a protected name.</exception>
    public async Task<ClaimRecord> AddClaimAsync(long accountId, ClaimPattern pattern, bool allowProtected, string actor, CancellationToken cancellationToken)
    {
        await using var connection = await this.database.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await VersioneerDatabase.BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        await this.database.LockAsync(connection, transaction, DatabaseLock.Claims, cancellationToken).ConfigureAwait(false);
        var claim = await this.EnsureClaimAsync(connection, transaction, accountId, pattern, allowProtected, actor, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return claim;
    }

    /// <summary>Lists an account's claims.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The claims.</returns>
    public async Task<IReadOnlyList<ClaimRecord>> ListClaimsAsync(long accountId, CancellationToken cancellationToken)
    {
        await using var connection = await this.database.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await this.ReadClaimsAsync(connection, null, "where account_id = $1", [accountId], cancellationToken).ConfigureAwait(false);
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
        ArgumentNullException.ThrowIfNull(jti);
        await using var connection = await this.database.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (var cleanup = this.database.Command(connection, null, this.database.Statements.DeleteExpiredAssertions))
        {
            await cleanup.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var command = this.database.Command(
            connection,
            null,
            this.database.Statements.InsertAssertion,
            issuer,
            jti.Length > MaxJtiLength ? "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(jti))) : jti,
            expiresAt);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9-]{0,38}$", RegexOptions.CultureInvariant)]
    private static partial Regex AccountName();

    private async Task<IReadOnlyList<ClaimRecord>> ReadClaimsAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string where,
        object?[] parameters,
        CancellationToken cancellationToken)
    {
        await using var command = this.database.Command(
            connection,
            transaction,
            $"select id, account_id, ecosystem, pattern, protected_override, created_at from claims {where} order by id",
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
                reader.GetBoolean(4),
                reader.GetUtc(5)));
        }

        return claims;
    }

    private async Task<ClaimRecord> EnsureClaimAsync(
        DbConnection connection,
        DbTransaction transaction,
        long accountId,
        ClaimPattern pattern,
        bool allowProtected,
        string actor,
        CancellationToken cancellationToken)
    {
        if (pattern.Pattern.Length > MaxPatternLength)
        {
            throw new ManagementException(ManagementError.InvalidRequest, $"A pattern has at most {MaxPatternLength} characters.");
        }

        var candidates = await this.ReadClaimsAsync(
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

        await using var command = this.database.Command(
            connection,
            transaction,
            this.database.Statements.InsertClaim,
            accountId,
            pattern.Ecosystem,
            pattern.Pattern,
            pattern.NormalizedPattern,
            pattern.IsPrefix,
            isProtected != null);
        long id;
        DateTime createdAt;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            id = reader.GetInt64(0);
            createdAt = reader.GetUtc(1);
        }

        await AuditLog.AppendAsync(
            this.database,
            connection,
            transaction,
            actor,
            "claim.created",
            pattern.ToString(),
            AuditLog.Details(("protectedOverride", isProtected != null ? isProtected.Value.Entry.Name : null)),
            cancellationToken).ConfigureAwait(false);
        return new ClaimRecord(id, accountId, pattern, isProtected != null, createdAt);
    }
}
