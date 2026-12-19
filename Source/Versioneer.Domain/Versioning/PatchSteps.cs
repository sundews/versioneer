// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PatchSteps.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

using System;
using NuGet.Versioning;

/// <summary>
/// Patch steps (ADR 0023): a <c>three-part</c> package can count its ordinary patches in steps of 10 or 100, so the
/// patches between two ordinary releases are left for hotfixes of the lower one: 1.3.0, 1.3.10, 1.3.20, with 1.3.11 to
/// 1.3.19 for hotfixes of 1.3.10. A step of 1 counts as before and leaves no room. SPP's <c>SppPatchStep</c> follows
/// the same rules.
/// </summary>
public static class PatchSteps
{
    /// <summary>The step that counts as before.</summary>
    public const int Default = 1;

    /// <summary>Gets a value indicating whether a step is allowed: 1, 10 or 100.</summary>
    /// <param name="step">The step.</param>
    /// <returns><c>true</c> if it is.</returns>
    public static bool IsValid(int step) => step is 1 or 10 or 100;

    /// <summary>Gets the step that applies to a scheme: the package's step in <c>three-part</c>, otherwise 1.</summary>
    /// <param name="scheme">The scheme, or <c>null</c> before the package has one.</param>
    /// <param name="step">The package's step.</param>
    /// <returns>The step to count with.</returns>
    public static int For(VersioningScheme? scheme, int step) => scheme is null or { Kind: SchemeKind.ThreePart } ? step : Default;

    /// <summary>
    /// Gets the boundary after a patch: the next ordinary patch, <c>(patch / step + 1) * step</c>; with step 1, the
    /// patch plus 1.
    /// </summary>
    /// <param name="patch">The patch.</param>
    /// <param name="step">The step.</param>
    /// <returns>The boundary.</returns>
    public static int Boundary(int patch, int step)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(step, 1);
        return ((patch / step) + 1) * step;
    }

    /// <summary>
    /// Gets a value indicating whether a version is in the room of a release: in its <c>Major.Minor</c>, with a patch
    /// above the release's and below the boundary after it. With step 1 the room is empty.
    /// </summary>
    /// <param name="version">The version.</param>
    /// <param name="release">The release, e.g. the release base.</param>
    /// <param name="step">The step.</param>
    /// <returns><c>true</c> if it is.</returns>
    public static bool IsInRoom(NuGetVersion version, NuGetVersion release, int step)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(release);
        return step > Default
            && version.Major == release.Major
            && version.Minor == release.Minor
            && version.Patch > release.Patch
            && version.Patch < Boundary(release.Patch, step);
    }

    /// <summary>Gets a value indicating whether the room of a release is full: its next patch is the boundary.</summary>
    /// <param name="release">The release.</param>
    /// <param name="step">The step.</param>
    /// <returns><c>true</c> if it is, always with step 1.</returns>
    public static bool IsRoomFull(NuGetVersion release, int step)
    {
        ArgumentNullException.ThrowIfNull(release);
        return release.Patch + 1 >= Boundary(release.Patch, step);
    }
}
