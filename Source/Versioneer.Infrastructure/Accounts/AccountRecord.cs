// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AccountRecord.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Accounts;

using System;
using System.Collections.Generic;
using Versioneer.Domain.Names;

/// <summary>A user or organization (plan §5.1).</summary>
/// <param name="Id">The ID.</param>
/// <param name="Name">The name, unique ignoring case.</param>
/// <param name="Kind"><c>user</c> or <c>organization</c>.</param>
/// <param name="CreatedAt">When it was created.</param>
public sealed record AccountRecord(long Id, string Name, string Kind, DateTime CreatedAt);

/// <summary>A name claim (plan §6).</summary>
/// <param name="Id">The ID.</param>
/// <param name="AccountId">The owning account.</param>
/// <param name="Pattern">The pattern.</param>
/// <param name="DefaultScheme">The scheme new packages under the claim get, or <c>null</c>.</param>
/// <param name="ProtectedOverride">Whether an admin allowed it to overlap a protected name.</param>
/// <param name="CreatedAt">When it was created.</param>
public sealed record ClaimRecord(long Id, long AccountId, ClaimPattern Pattern, string? DefaultScheme, bool ProtectedOverride, DateTime CreatedAt);

/// <summary>A deploy key (plan §7.2). Only the public key is stored.</summary>
/// <param name="Id">The key ID: the assertion's <c>kid</c>, <c>iss</c> and <c>sub</c>.</param>
/// <param name="AccountId">The owning account.</param>
/// <param name="AccountName">The owning account's name.</param>
/// <param name="Name">The key's name, unique in the account.</param>
/// <param name="PublicKey">The SubjectPublicKeyInfo, base64.</param>
/// <param name="Patterns">The patterns the key may version, e.g. <c>nuget/Sundew*</c>.</param>
/// <param name="AllowStable">Whether the key may allocate stable versions.</param>
/// <param name="AllowPrerelease">Whether the key may compute prereleases.</param>
/// <param name="AllowedNetworks">CIDR ranges the assertion may come from, or <c>null</c> for any.</param>
/// <param name="ExpiresAt">When the key expires.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="RevokedAt">When it was revoked, or <c>null</c>.</param>
/// <param name="LastUsedAt">When a token was last issued for it.</param>
public sealed record DeployKeyRecord(
    string Id,
    long AccountId,
    string AccountName,
    string Name,
    string PublicKey,
    IReadOnlyList<string> Patterns,
    bool AllowStable,
    bool AllowPrerelease,
    IReadOnlyList<string>? AllowedNetworks,
    DateTime ExpiresAt,
    DateTime CreatedAt,
    DateTime? RevokedAt,
    DateTime? LastUsedAt);

/// <summary>A deploy key to create.</summary>
/// <param name="Name">The key's name.</param>
/// <param name="PublicKey">The SubjectPublicKeyInfo, base64, already checked to be ECDSA P-256.</param>
/// <param name="Patterns">The patterns; each is claimed for the account if it isn't covered yet.</param>
/// <param name="AllowStable">Whether the key may allocate stable versions.</param>
/// <param name="AllowPrerelease">Whether the key may compute prereleases.</param>
/// <param name="AllowedNetworks">CIDR ranges, or <c>null</c>.</param>
/// <param name="ExpiresAt">When the key expires. Mandatory.</param>
public sealed record NewDeployKey(
    string Name,
    string PublicKey,
    IReadOnlyList<ClaimPattern> Patterns,
    bool AllowStable,
    bool AllowPrerelease,
    IReadOnlyList<string>? AllowedNetworks,
    DateTime ExpiresAt);

/// <summary>An entry of the append-only audit log.</summary>
/// <param name="Id">The ID.</param>
/// <param name="At">When it happened.</param>
/// <param name="Actor">Who did it.</param>
/// <param name="Action">What was done, e.g. <c>claim.created</c>.</param>
/// <param name="Target">What it was done to, e.g. <c>nuget/Sundew*</c>.</param>
/// <param name="Details">Details as a JSON object, or <c>null</c>.</param>
public sealed record AuditEvent(long Id, DateTime At, string Actor, string Action, string Target, string? Details);
