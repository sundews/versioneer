// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TakeLeaseRequest.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Leases;

/// <summary>A request to take a package's lease (ADR 0022).</summary>
/// <param name="Ecosystem">The ecosystem.</param>
/// <param name="Name">The package name.</param>
/// <param name="Holder">The workload identity that takes it.</param>
/// <param name="Stage">The stage of the build.</param>
/// <param name="Commit">The commit the build is built from, or <c>null</c>.</param>
/// <param name="RunAttempt">The run's attempt, or <c>null</c>.</param>
/// <param name="HoldSeconds">How long the client wants to hold it, or <c>null</c> for the default; capped by the server.</param>
/// <param name="AccountId">The account a new package is created under, or <c>null</c>.</param>
public sealed record TakeLeaseRequest(
    string Ecosystem,
    string Name,
    LeaseHolder Holder,
    string? Stage,
    string? Commit,
    string? RunAttempt,
    int? HoldSeconds,
    long? AccountId);
