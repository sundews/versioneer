// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AllocationRecord.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Allocation;

using System;
using NuGet.Versioning;
using Versioneer.Domain.Versioning;

/// <summary>A stable version handed out from a line's counter. Never deleted; a version that is never pushed is a gap.</summary>
/// <param name="PackageId">The package ID.</param>
/// <param name="Line">The line the version is in.</param>
/// <param name="Version">The version, including metadata.</param>
/// <param name="Stage">The stage that requested it.</param>
/// <param name="Bump">The bump that was requested.</param>
/// <param name="RunIdentity">The CI run that requested it (plan §3.4), or <c>null</c>.</param>
/// <param name="Actor">Who asked: the deploy key, trust policy or admin, or <c>null</c>.</param>
/// <param name="CreatedAt">When it was allocated (UTC, database clock).</param>
/// <param name="Commit">The commit it was built from (ADR 0021), lower case, or <c>null</c>.</param>
/// <param name="Id">The allocation's ID when it was read from the store, otherwise <c>null</c>.</param>
public sealed record AllocationRecord(
    long PackageId,
    Line Line,
    NuGetVersion Version,
    string Stage,
    Bump Bump,
    string? RunIdentity,
    string? Actor,
    DateTime CreatedAt,
    string? Commit = null,
    long? Id = null);
