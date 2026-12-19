// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersionInput.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

using NuGet.Versioning;

/// <summary>The input to <see cref="VersionCalculator"/>, matching the arguments of SPP's <c>PackageVersioner.GetVersion</c>.</summary>
/// <param name="Mode">The versioning mode.</param>
/// <param name="BaseVersion">The base version.</param>
/// <param name="IsStable">Whether this is a stable build.</param>
/// <param name="Stage">The stage name, used by <c>{Stage}</c> and the default prerelease label.</param>
/// <param name="PrereleaseFormat">The prerelease format, or <c>null</c> for the default label.</param>
/// <param name="Prefix">The prerelease prefix.</param>
/// <param name="Postfix">The prerelease postfix.</param>
/// <param name="Metadata">The build metadata.</param>
/// <param name="MetadataFormat">The metadata format.</param>
/// <param name="Parameter">The value of <c>{Parameter}</c>.</param>
/// <param name="ForceVersion">A version, or a version format, that replaces the computed version.</param>
/// <param name="VersionFormat">A version format applied to the base; the mode then becomes <see cref="VersioningMode.NoChange"/>.</param>
public sealed record VersionInput(
    VersioningMode Mode,
    NuGetVersion BaseVersion,
    bool IsStable,
    string Stage,
    string? PrereleaseFormat = null,
    string? Prefix = null,
    string? Postfix = null,
    string? Metadata = null,
    string? MetadataFormat = null,
    string? Parameter = null,
    string? ForceVersion = null,
    string? VersionFormat = null);
