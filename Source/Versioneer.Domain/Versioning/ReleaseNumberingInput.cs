// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseNumberingInput.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

using System;
using System.Collections.Generic;
using NuGet.Versioning;
using Versioneer.Domain.Ecosystems;

/// <summary>The input to <see cref="ReleaseNumbering.Next"/>.</summary>
/// <param name="Subject">The package, named in messages.</param>
/// <param name="Scheme">The scheme to number with.</param>
/// <param name="PatchStep">The patch step that applies to the scheme (<see cref="PatchSteps.For"/>).</param>
/// <param name="Taken">Every stable version taken: each release tag and pending marker, on the build's history or not. Prereleases are ignored.</param>
/// <param name="ReleaseBase">The release base A: the highest release tag or pending marker on the build's history, or <c>null</c>.</param>
/// <param name="Hotfix">Whether the build is a hotfix of the release base (ADR 0023).</param>
/// <param name="Bump">The bump.</param>
/// <param name="ConfiguredBase">The configured base version, used before the first release.</param>
/// <param name="IsStable">Whether the build is stable.</param>
/// <param name="Stage">The stage, used by the prerelease label.</param>
/// <param name="PrereleaseFormat">The prerelease format, or <c>null</c> for the default label.</param>
/// <param name="Prefix">The prerelease prefix.</param>
/// <param name="Postfix">The prerelease postfix.</param>
/// <param name="Metadata">The build metadata.</param>
/// <param name="MetadataFormat">The metadata format.</param>
/// <param name="Parameter">The value of <c>{Parameter}</c>.</param>
/// <param name="ForceVersion">A stable version that replaces the computed one, for a stable build; ignored for a prerelease.</param>
/// <param name="UtcNow">The time, for the calendar line and the prerelease label.</param>
/// <param name="Ecosystem">The ecosystem whose version rules apply.</param>
/// <param name="Remedies">The ways out the refusals name; <see cref="ReleaseRemedies.Client"/> when <c>null</c>.</param>
public sealed record ReleaseNumberingInput(
    string Subject,
    VersioningScheme Scheme,
    int PatchStep,
    IReadOnlyList<TakenVersion> Taken,
    NuGetVersion? ReleaseBase,
    bool Hotfix,
    Bump Bump,
    NuGetVersion? ConfiguredBase,
    bool IsStable,
    string Stage,
    string? PrereleaseFormat,
    string? Prefix,
    string? Postfix,
    string? Metadata,
    string? MetadataFormat,
    string? Parameter,
    string? ForceVersion,
    DateTime UtcNow,
    IEcosystem Ecosystem,
    ReleaseRemedies? Remedies = null);
