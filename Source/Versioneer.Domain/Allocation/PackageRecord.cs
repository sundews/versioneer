// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PackageRecord.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Allocation;

using System;
using Versioneer.Domain.Versioning;

/// <summary>A package's versioning state, read under the package's lock.</summary>
/// <param name="Id">The package ID.</param>
/// <param name="Scheme">The package's scheme (ADR 0010), or <c>null</c> until one is set.</param>
/// <param name="CurrentLine">The current line (plan §3.3), or <c>null</c> before the first stable allocation.</param>
/// <param name="LastBump">The last bump that moved the line.</param>
/// <param name="LastPrereleaseAt">The timestamp of the last prerelease label (plan §3.5).</param>
/// <param name="StableAllocationsPerHour">The per-line rate limit for stable allocations.</param>
/// <param name="HasExpectedFeed">Whether the package has an expected feed (plan §4).</param>
/// <param name="PatchStep">The step of the ordinary patches (ADR 0023): 1, 10 or 100; more than 1 only in <c>three-part</c>.</param>
public sealed record PackageRecord(
    long Id,
    VersioningScheme? Scheme,
    Line? CurrentLine,
    LastBump? LastBump,
    DateTime? LastPrereleaseAt,
    int StableAllocationsPerHour,
    bool HasExpectedFeed,
    int PatchStep = PatchSteps.Default);
