// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TrustPolicyRecord.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Accounts;

using System;
using Versioneer.Domain.Names;
using Versioneer.Domain.Trust;

/// <summary>A trust policy (plan §7.1): which CI jobs of an issuer may version names under a pattern.</summary>
/// <param name="Id">The ID.</param>
/// <param name="AccountId">The owning account.</param>
/// <param name="AccountName">The owning account's name.</param>
/// <param name="Name">The policy's name, unique in the account.</param>
/// <param name="Pattern">The names it covers; claimed for the account.</param>
/// <param name="Issuer">The configured issuer's name, e.g. <c>github</c>.</param>
/// <param name="Match">What it matches in a job's identity.</param>
/// <param name="AllowStable">Whether matching jobs may allocate stable versions.</param>
/// <param name="AllowPrerelease">Whether matching jobs may compute prereleases.</param>
/// <param name="AllowBump">Whether matching jobs may bump the line.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="UpdatedAt">When it was last changed.</param>
public sealed record TrustPolicyRecord(
    long Id,
    long AccountId,
    string AccountName,
    string Name,
    ClaimPattern Pattern,
    string Issuer,
    TrustPolicyMatch Match,
    bool AllowStable,
    bool AllowPrerelease,
    bool AllowBump,
    DateTime CreatedAt,
    DateTime UpdatedAt);

/// <summary>A trust policy to create or update.</summary>
/// <param name="Name">The policy's name.</param>
/// <param name="Issuer">The configured issuer's name.</param>
/// <param name="Match">What it matches.</param>
/// <param name="AllowStable">Whether matching jobs may allocate stable versions.</param>
/// <param name="AllowPrerelease">Whether matching jobs may compute prereleases.</param>
/// <param name="AllowBump">Whether matching jobs may bump the line.</param>
/// <param name="RepositoryId">The repository's ID to pin, or <c>null</c> to pin it on first use. Needs an exact repository.</param>
/// <param name="OwnerId">The owner's ID to pin, or <c>null</c> to pin it on first use.</param>
public sealed record NewTrustPolicy(
    string Name,
    string Issuer,
    TrustPolicyMatch Match,
    bool AllowStable,
    bool AllowPrerelease,
    bool AllowBump,
    string? RepositoryId,
    string? OwnerId);

/// <summary>An owner's or repository's immutable ID, pinned for an account and issuer (plan §7.1).</summary>
/// <param name="AccountId">The account.</param>
/// <param name="Issuer">The configured issuer's name.</param>
/// <param name="Kind"><see cref="OwnerKind"/> or <see cref="RepositoryKind"/>.</param>
/// <param name="Path">The owner or repository path, lower case.</param>
/// <param name="Id">The ID.</param>
/// <param name="PinnedAt">When it was pinned.</param>
public sealed record TrustPin(long AccountId, string Issuer, string Kind, string Path, string Id, DateTime PinnedAt)
{
    /// <summary>The kind of an owner's pin.</summary>
    public const string OwnerKind = "owner";

    /// <summary>The kind of a repository's pin.</summary>
    public const string RepositoryKind = "repository";
}
