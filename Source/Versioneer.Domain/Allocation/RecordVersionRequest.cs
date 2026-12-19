// --------------------------------------------------------------------------------------------------------------------
// <copyright file="RecordVersionRequest.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Allocation;

using System;

/// <summary>
/// Records a stable version the client chose, e.g. SPP's <c>forceVersion</c> (plan §9, <c>versions:record</c>,
/// ADR 0010), so the counter counts it at once.
/// </summary>
/// <param name="Ecosystem">The ecosystem.</param>
/// <param name="Name">The package name.</param>
/// <param name="Version">The version, without a prerelease label.</param>
/// <param name="Scheme">The scheme: required while the package has none, otherwise a check.</param>
/// <param name="Metadata">Build metadata to add, if the version has none.</param>
/// <param name="Stage">The stage name.</param>
/// <param name="RunIdentity">The CI run. A re-run of the same run gets the same allocation back.</param>
/// <param name="Actor">Who asked.</param>
/// <param name="AccountId">The account the package is created under if it doesn't exist yet.</param>
/// <param name="Commit">The commit the version is built from (ADR 0021), or <c>null</c>.</param>
/// <param name="LeaseId">The package's lease the caller holds (ADR 0022), or <c>null</c>; recording with it ends it.</param>
public sealed record RecordVersionRequest(
    string Ecosystem,
    string Name,
    string Version,
    string? Scheme = null,
    string? Metadata = null,
    string? Stage = null,
    string? RunIdentity = null,
    string? Actor = null,
    long? AccountId = null,
    string? Commit = null,
    Guid? LeaseId = null);
