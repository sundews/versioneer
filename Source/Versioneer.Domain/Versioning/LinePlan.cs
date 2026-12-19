// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LinePlan.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

using NuGet.Versioning;

/// <summary>The result of <see cref="LinePlanner.Plan"/>: where the version comes from, and how the package's line changes.</summary>
/// <param name="BaseVersion">The base version to compute the version from.</param>
/// <param name="TargetLine">The line the version is in.</param>
/// <param name="Allocates">Whether the version is a stable allocation from the line's counter.</param>
/// <param name="CurrentLine">The package's current line after the request.</param>
/// <param name="LineMoved">Whether the request moved the current line.</param>
/// <param name="LastBump">The package's last bump after the request.</param>
public sealed record LinePlan(
    NuGetVersion BaseVersion,
    Line TargetLine,
    bool Allocates,
    Line? CurrentLine,
    bool LineMoved,
    LastBump? LastBump);
