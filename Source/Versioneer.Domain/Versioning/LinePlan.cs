// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LinePlan.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

using NuGet.Versioning;

/// <summary>Where a version comes from: the result of <see cref="LinePlanner"/>.</summary>
/// <param name="BaseVersion">The base version to compute the version from.</param>
/// <param name="TargetLine">The line the version is in.</param>
public sealed record LinePlan(NuGetVersion BaseVersion, Line TargetLine);
