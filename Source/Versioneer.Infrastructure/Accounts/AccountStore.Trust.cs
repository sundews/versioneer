// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AccountStore.Trust.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Accounts;

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Domain.Management;
using Versioneer.Domain.Names;
using Versioneer.Domain.Trust;

/// <content>Trust policies and pins (plan §7.1).</content>
public sealed partial class AccountStore
{
    /// <summary>The longest repository or owner a key of every provider holds.</summary>
    public const int MaxRepositoryLength = 300;

    /// <summary>The longest owner or repository ID that can be pinned.</summary>
    public const int MaxPinnedIdLength = 400;

    /// <summary>
    /// Sets the trust policies of an account for a pattern, as <c>vnr trust apply</c> does: listed policies are created or
    /// updated by name, the pattern's other policies are deleted, and the pattern is claimed for the account (§6.1).
    /// IDs given with a policy replace the pins for its owner and repository.
    /// </summary>
    /// <param name="accountId">The account.</param>
    /// <param name="pattern">The names the policies cover.</param>
    /// <param name="policies">The policies.</param>
    /// <param name="allowProtected">Whether an admin allows the pattern to overlap a protected name.</param>
    /// <param name="actor">Who asked.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The pattern's policies afterwards.</returns>
    /// <exception cref="ManagementException">The pattern can't be claimed, or a name is used for another pattern.</exception>
    public async Task<IReadOnlyList<TrustPolicyRecord>> ApplyTrustPoliciesAsync(
        long accountId,
        ClaimPattern pattern,
        IReadOnlyList<NewTrustPolicy> policies,
        bool allowProtected,
        string actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(policies);
        if (policies.GroupBy(x => x.Name, StringComparer.Ordinal).FirstOrDefault(x => x.Count() > 1) is { } duplicate)
        {
            throw new ManagementException(ManagementError.InvalidRequest, $"The policy name '{duplicate.Key}' is used twice.");
        }

        await using var connection = await this.database.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await VersioneerDatabase.BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        await this.database.LockAsync(connection, transaction, DatabaseLock.Claims, cancellationToken).ConfigureAwait(false);
        await this.EnsureClaimAsync(connection, transaction, accountId, pattern, allowProtected, actor, cancellationToken).ConfigureAwait(false);
        var existing = await this.ReadTrustPoliciesAsync(connection, transaction, "where p.account_id = $1", [accountId], cancellationToken).ConfigureAwait(false);
        foreach (var policy in policies)
        {
            if (policy.Match.Repository.Length > MaxRepositoryLength)
            {
                throw new ManagementException(ManagementError.InvalidRequest, $"Policy '{policy.Name}': a repository has at most {MaxRepositoryLength} characters.");
            }

            if (policy.OwnerId?.Length > MaxPinnedIdLength || policy.RepositoryId?.Length > MaxPinnedIdLength)
            {
                throw new ManagementException(ManagementError.InvalidRequest, $"Policy '{policy.Name}': an owner or repository ID has at most {MaxPinnedIdLength} characters.");
            }

            var target = $"{pattern}#{policy.Name}";
            var current = existing.FirstOrDefault(x => x.Name == policy.Name);
            if (current != null && !current.Pattern.Equals(pattern))
            {
                throw new ManagementException(ManagementError.TrustPolicyExists, $"The account's policy '{policy.Name}' is for {current.Pattern}. Remove it there first, or use another name.");
            }

            var details = AuditLog.Details(
                ("issuer", policy.Issuer),
                ("repository", policy.Match.Repository),
                ("workflows", Join(policy.Match.Workflows)),
                ("refs", Join(policy.Match.Refs)),
                ("environments", Join(policy.Match.Environments)),
                ("allow", string.Join(' ', Allowed(policy.AllowStable, policy.AllowPrerelease, policy.AllowBump))));
            if (current == null)
            {
                await using var insert = this.database.Command(
                    connection,
                    transaction,
                    """
                    insert into trust_policies (account_id, name, ecosystem, pattern, issuer, repository, workflows, refs, environments, allow_stable, allow_prerelease, allow_bump)
                    values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)
                    """,
                    [accountId, policy.Name, pattern.Ecosystem, pattern.Pattern, .. PolicyValues(policy)]);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                await AuditLog.AppendAsync(this.database, connection, transaction, actor, "trust-policy.created", target, details, cancellationToken).ConfigureAwait(false);
            }
            else if (current.Issuer != policy.Issuer || !current.Match.Equals(policy.Match)
                || current.AllowStable != policy.AllowStable || current.AllowPrerelease != policy.AllowPrerelease || current.AllowBump != policy.AllowBump)
            {
                await using var update = this.database.Command(
                    connection,
                    transaction,
                    $"""
                    update trust_policies set issuer = $2, repository = $3, workflows = $4, refs = $5, environments = $6,
                        allow_stable = $7, allow_prerelease = $8, allow_bump = $9, updated_at = {this.database.Statements.Now}
                    where id = $1
                    """,
                    [current.Id, .. PolicyValues(policy)]);
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                await AuditLog.AppendAsync(this.database, connection, transaction, actor, "trust-policy.updated", target, details, cancellationToken).ConfigureAwait(false);
            }

            if (policy.OwnerId != null && policy.Match.Owner is { } owner)
            {
                await this.SetPinAsync(connection, transaction, accountId, policy.Issuer, TrustPin.OwnerKind, owner, policy.OwnerId, actor, cancellationToken).ConfigureAwait(false);
            }

            if (policy.RepositoryId != null)
            {
                if (!policy.Match.IsExactRepository)
                {
                    throw new ManagementException(ManagementError.InvalidRequest, $"Policy '{policy.Name}': a repository ID needs an exact repository, not {policy.Match.Repository}.");
                }

                await this.SetPinAsync(connection, transaction, accountId, policy.Issuer, TrustPin.RepositoryKind, policy.Match.Repository, policy.RepositoryId, actor, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var removed in existing.Where(x => x.Pattern.Equals(pattern) && policies.All(p => p.Name != x.Name)))
        {
            await using var delete = this.database.Command(connection, transaction, "delete from trust_policies where id = $1", removed.Id);
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await AuditLog.AppendAsync(this.database, connection, transaction, actor, "trust-policy.deleted", $"{pattern}#{removed.Name}", null, cancellationToken).ConfigureAwait(false);
        }

        var result = await this.ReadTrustPoliciesAsync(connection, transaction, "where p.account_id = $1", [accountId], cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return [.. result.Where(x => x.Pattern.Equals(pattern))];
    }

    /// <summary>Lists an account's trust policies.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The policies.</returns>
    public async Task<IReadOnlyList<TrustPolicyRecord>> ListTrustPoliciesAsync(long accountId, CancellationToken cancellationToken)
    {
        await using var connection = await this.database.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await this.ReadTrustPoliciesAsync(connection, null, "where p.account_id = $1", [accountId], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists the trust policies of every account for an issuer, to match a token against.</summary>
    /// <param name="issuer">The configured issuer's name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The policies.</returns>
    public async Task<IReadOnlyList<TrustPolicyRecord>> FindTrustPoliciesAsync(string issuer, CancellationToken cancellationToken)
    {
        await using var connection = await this.database.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await this.ReadTrustPoliciesAsync(connection, null, "where p.issuer = $1", [issuer], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a trust policy. Tokens already issued through it stay valid until they expire (at most 15 minutes).</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="name">The policy's name.</param>
    /// <param name="actor">Who asked.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    /// <exception cref="ManagementException">The policy doesn't exist in the account.</exception>
    public async Task DeleteTrustPolicyAsync(long accountId, string name, string actor, CancellationToken cancellationToken)
    {
        await using var connection = await this.database.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await VersioneerDatabase.BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        string target;
        await using (var command = this.database.Command(
            connection,
            transaction,
            this.database.Statements.DeleteTrustPolicy,
            accountId,
            name))
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new ManagementException(ManagementError.TrustPolicyNotFound, $"The account has no trust policy '{name}'.");
            }

            target = $"{reader.GetString(0)}/{reader.GetString(1)}#{name}";
        }

        await AuditLog.AppendAsync(this.database, connection, transaction, actor, "trust-policy.deleted", target, null, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists the pins of accounts for an issuer.</summary>
    /// <param name="accountIds">The accounts.</param>
    /// <param name="issuer">The configured issuer's name, or <c>null</c> for all issuers.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The pins.</returns>
    public async Task<IReadOnlyList<TrustPin>> ListTrustPinsAsync(IReadOnlyCollection<long> accountIds, string? issuer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accountIds);
        await using var connection = await this.database.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = this.database.Command(
            connection,
            null,
            this.database.Statements.ListTrustPins,
            accountIds.ToArray(),
            issuer);
        var pins = new List<TrustPin>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            pins.Add(new TrustPin(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetUtc(5)));
        }

        return pins;
    }

    /// <summary>
    /// Pins an ID on first use: stores it unless the path is pinned already, and returns the pinned ID, so two instances
    /// pinning at once agree on one.
    /// </summary>
    /// <param name="accountId">The account.</param>
    /// <param name="issuer">The configured issuer's name.</param>
    /// <param name="kind"><see cref="TrustPin.OwnerKind"/> or <see cref="TrustPin.RepositoryKind"/>.</param>
    /// <param name="path">The owner or repository path.</param>
    /// <param name="id">The ID the token reports.</param>
    /// <param name="actor">Who is pinning: the token's subject.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The pinned ID.</returns>
    public async Task<string> PinOnFirstUseAsync(long accountId, string issuer, string kind, string path, string id, string actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        await using var connection = await this.database.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await VersioneerDatabase.BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        await using (var insert = this.database.Command(
            connection,
            transaction,
            this.database.Statements.InsertTrustPin,
            accountId,
            issuer,
            kind,
            path.ToLowerInvariant(),
            id))
        {
            if (await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1)
            {
                await AuditLog.AppendAsync(this.database, connection, transaction, actor, "trust.pinned", $"{issuer}:{kind}:{path.ToLowerInvariant()}", AuditLog.Details(("id", id), ("source", "first-use")), cancellationToken).ConfigureAwait(false);
            }
        }

        await using var select = this.database.Command(
            connection,
            transaction,
            "select id from trust_pins where account_id = $1 and issuer = $2 and kind = $3 and path = $4",
            accountId,
            issuer,
            kind,
            path.ToLowerInvariant());
        var pinned = (string)(await select.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return pinned;
    }

    private static object?[] PolicyValues(NewTrustPolicy policy) =>
    [
        policy.Issuer,
        policy.Match.Repository,
        policy.Match.Workflows?.ToArray(),
        policy.Match.Refs?.ToArray(),
        policy.Match.Environments?.ToArray(),
        policy.AllowStable,
        policy.AllowPrerelease,
        policy.AllowBump,
    ];

    private static string? Join(IReadOnlyList<string>? values) => values == null ? null : string.Join(' ', values);

    private static IEnumerable<string> Allowed(bool stable, bool prerelease, bool bump)
    {
        if (stable)
        {
            yield return "stable";
        }

        if (prerelease)
        {
            yield return "prerelease";
        }

        if (bump)
        {
            yield return "bump";
        }
    }

    private async Task SetPinAsync(
        DbConnection connection,
        DbTransaction transaction,
        long accountId,
        string issuer,
        string kind,
        string path,
        string id,
        string actor,
        CancellationToken cancellationToken)
    {
        await using var command = this.database.Command(
            connection,
            transaction,
            this.database.Statements.SetTrustPin,
            accountId,
            issuer,
            kind,
            path.ToLowerInvariant(),
            id);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1)
        {
            await AuditLog.AppendAsync(this.database, connection, transaction, actor, "trust.pinned", $"{issuer}:{kind}:{path.ToLowerInvariant()}", AuditLog.Details(("id", id), ("source", "policy")), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<TrustPolicyRecord>> ReadTrustPoliciesAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string where,
        object?[] parameters,
        CancellationToken cancellationToken)
    {
        await using var command = this.database.Command(
            connection,
            transaction,
            $"""
            select p.id, p.account_id, a.name, p.name, p.ecosystem, p.pattern, p.issuer, p.repository, p.workflows, p.refs,
                   p.environments, p.allow_stable, p.allow_prerelease, p.allow_bump, p.created_at, p.updated_at
            from trust_policies p join accounts a on a.id = p.account_id
            {where}
            order by a.normalized_name, p.ecosystem, p.pattern, p.name
            """,
            parameters);
        var policies = new List<TrustPolicyRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!ClaimPattern.TryCreate(reader.GetString(4), reader.GetString(5), out var pattern, out var error)
                || !TrustPolicyMatch.TryCreate(
                    reader.GetString(7),
                    this.database.ReadStrings(reader, 8),
                    this.database.ReadStrings(reader, 9),
                    this.database.ReadStrings(reader, 10),
                    out var match,
                    out error))
            {
                throw new InvalidOperationException($"Invalid trust policy {reader.GetInt64(0)} in the database: {error}");
            }

            policies.Add(new TrustPolicyRecord(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                pattern,
                reader.GetString(6),
                match,
                reader.GetBoolean(11),
                reader.GetBoolean(12),
                reader.GetBoolean(13),
                reader.GetUtc(14),
                reader.GetUtc(15)));
        }

        return policies;
    }
}
