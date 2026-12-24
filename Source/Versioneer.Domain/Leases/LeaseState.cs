// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LeaseState.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Leases;

/// <summary>The state of a lease (ADR 0022).</summary>
public enum LeaseState
{
    /// <summary>In the package's waiting line; kept alive by polls.</summary>
    Waiting,

    /// <summary>The package's one held lease: its holder finds the release base and reserves its version in git; kept alive by renewals.</summary>
    Held,

    /// <summary>Over; see <see cref="LeaseEndReason"/>.</summary>
    Ended,
}
