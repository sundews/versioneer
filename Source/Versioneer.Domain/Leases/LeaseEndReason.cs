// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LeaseEndReason.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Leases;

/// <summary>Why a lease ended (ADR 0022).</summary>
public enum LeaseEndReason
{
    /// <summary>Its holder released it (<c>DELETE</c>), or left the waiting line.</summary>
    Released,

    /// <summary>A stable version was allocated or recorded with it.</summary>
    Allocated,

    /// <summary>A held lease that wasn't renewed within the expiry time.</summary>
    Expired,

    /// <summary>A held lease whose maximum hold time passed.</summary>
    Abandoned,

    /// <summary>A waiting entry that wasn't polled within the expiry time.</summary>
    Dropped,
}
