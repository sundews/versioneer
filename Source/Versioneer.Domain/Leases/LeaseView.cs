// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LeaseView.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Leases;

/// <summary>A lease as its holder sees it.</summary>
/// <param name="Lease">The lease.</param>
/// <param name="Position">0 when held or ended; otherwise how many live leases are ahead of it in the waiting line.</param>
/// <param name="PatchStep">
/// The package's patch step as it counts (ADR 0023): 1, 10 or 100; 1 for a scheme other than <c>three-part</c>. The
/// holder looks for a hotfix only when it is more than 1.
/// </param>
public sealed record LeaseView(LeaseRecord Lease, int Position, int PatchStep = 1);
