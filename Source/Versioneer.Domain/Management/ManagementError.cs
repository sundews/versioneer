// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ManagementError.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Management;

/// <summary>Why a request to manage accounts, claims, deploy keys or packages was rejected. The names are part of the API.</summary>
public enum ManagementError
{
    /// <summary>The request is malformed.</summary>
    InvalidRequest,

    /// <summary>An account with the name exists.</summary>
    AccountExists,

    /// <summary>The account doesn't exist.</summary>
    AccountNotFound,

    /// <summary>The name pattern is invalid, e.g. a prefix shorter than four characters.</summary>
    InvalidPattern,

    /// <summary>The pattern overlaps another account's claim.</summary>
    ClaimConflict,

    /// <summary>The pattern overlaps a protected name (plan §6.3).</summary>
    ProtectedName,

    /// <summary>The claim doesn't exist.</summary>
    ClaimNotFound,

    /// <summary>The deploy key doesn't exist.</summary>
    DeployKeyNotFound,

    /// <summary>A deploy key with the name exists in the account.</summary>
    DeployKeyExists,

    /// <summary>The public key isn't an ECDSA P-256 key in a supported format.</summary>
    InvalidPublicKey,

    /// <summary>The package exists.</summary>
    PackageExists,

    /// <summary>The package doesn't exist.</summary>
    PackageNotFound,

    /// <summary>The new scheme wouldn't continue above every existing version (ADR 0010).</summary>
    SchemeChangeRejected,

    /// <summary>The trust policy doesn't exist.</summary>
    TrustPolicyNotFound,

    /// <summary>A trust policy with the name exists in the account, for another pattern.</summary>
    TrustPolicyExists,

    /// <summary>The server may not fetch the feed: the source isn't supported, or the guard refuses its URL (ADR 0016).</summary>
    FeedNotAllowed,

    /// <summary>The feed can't be read: unreachable, needs credentials, or answered something unexpected.</summary>
    FeedUnavailable,

    /// <summary>The feed doesn't know the package.</summary>
    FeedPackageNotFound,

    /// <summary>Versioneer has never seen the version: it was neither allocated nor observed on a feed or import (ADR 0017).</summary>
    VersionNotFound,

    /// <summary>The feed credential doesn't exist (ADR 0018).</summary>
    FeedCredentialNotFound,

    /// <summary>The server stores no feed credentials: it has no <c>Versioneer:Feeds:CredentialKey</c> (ADR 0018).</summary>
    FeedCredentialsDisabled,
}
