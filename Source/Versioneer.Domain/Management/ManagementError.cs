// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ManagementError.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Management;

/// <summary>Why a request to manage accounts, claims or trust policies was rejected. The names are part of the API.</summary>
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

    /// <summary>The trust policy doesn't exist.</summary>
    TrustPolicyNotFound,

    /// <summary>A trust policy with the name exists in the account, for another pattern.</summary>
    TrustPolicyExists,
}
