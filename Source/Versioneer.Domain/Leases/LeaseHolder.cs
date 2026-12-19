// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LeaseHolder.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Leases;

/// <summary>Who takes or uses a lease: a workload identity (ADR 0022).</summary>
/// <param name="Subject">The caller's subject, e.g. <c>oidc:github:acme/Acme.Tool</c>.</param>
/// <param name="Repository">The workload's repository, or <c>null</c>.</param>
/// <param name="RunIdentity">The CI run, from the token, or <c>null</c>.</param>
/// <param name="IsAdmin">Whether the caller is the admin, who may read and release any lease.</param>
public sealed record LeaseHolder(string Subject, string? Repository, string? RunIdentity, bool IsAdmin = false);
