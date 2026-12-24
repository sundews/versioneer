// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LinePlanner.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

using System;
using NuGet.Versioning;

/// <summary>
/// Applies the bump rules (ADR 0002, ADR 0022, <c>Spec/bump-vectors.json</c>): which line a build counts in and which
/// base version it starts from.
/// </summary>
public static class LinePlanner
{
    /// <summary>
    /// Plans a build without a release on its history: it counts in the line of the configured base, or in the line a
    /// bump of it starts.
    /// </summary>
    /// <param name="mode">The counting mode of the package's scheme (<see cref="VersioningScheme.CountingMode"/>).</param>
    /// <param name="baseVersion">The configured base version, or the start of a calendar scheme's period.</param>
    /// <param name="bump">The requested bump.</param>
    /// <returns>The plan.</returns>
    /// <exception cref="VersioningException">There is no base version, or the scheme doesn't have the bump.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The mode isn't an automatic mode.</exception>
    public static LinePlan Plan(VersioningMode mode, NuGetVersion? baseVersion, Bump bump)
    {
        CheckMode(mode);
        if (bump == Bump.Patch && mode == VersioningMode.AutomaticLatestPatch)
        {
            throw new VersioningException(
                VersioningError.OperationNotSupportedForScheme,
                "A patch bump needs the four-part scheme. In three-part every stable build already gets a new patch.");
        }

        if (baseVersion == null)
        {
            throw new VersioningException(
                VersioningError.BaseRequired,
                "No release tag or pending marker is on this commit's history, so the first version needs a base: pass --base, e.g. 1.0, or set base in versioneer.yml.");
        }

        var target = Line.Of(baseVersion, mode).Bumped(bump);
        return new LinePlan(bump == Bump.None ? baseVersion : WithMetadata(target.ToVersion(), baseVersion), target);
    }

    /// <summary>
    /// Plans a build from its release base, the highest stable version on its history (ADR 0022): the bump applies to
    /// it. <see cref="Bump.None"/> stays in the base's line (the next patch in three-part, the next revision in
    /// four-part); <see cref="Bump.Patch"/> is the next patch line in four-part (the caller passes
    /// <see cref="Bump.None"/> for it in three-part); <see cref="Bump.Minor"/> and <see cref="Bump.Major"/> start their
    /// lines.
    /// </summary>
    /// <param name="mode">The counting mode of the package's scheme (<see cref="VersioningScheme.CountingMode"/>).</param>
    /// <param name="releaseBase">The release base.</param>
    /// <param name="bump">The requested bump.</param>
    /// <returns>The plan.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The mode isn't an automatic mode.</exception>
    public static LinePlan PlanFromRelease(VersioningMode mode, NuGetVersion releaseBase, Bump bump)
    {
        ArgumentNullException.ThrowIfNull(releaseBase);
        CheckMode(mode);
        var baseLine = Line.Of(releaseBase, mode);
        var target = bump == Bump.Patch && !baseLine.IsRevisionLine ? baseLine : baseLine.Bumped(bump);
        return new LinePlan(target.ToVersion(), target);
    }

    private static void CheckMode(VersioningMode mode)
    {
        if (!VersionCalculator.UsesLine(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Only the automatic modes have a line.");
        }
    }

    private static NuGetVersion WithMetadata(NuGetVersion version, NuGetVersion source) =>
        string.IsNullOrEmpty(source.Metadata)
            ? version
            : VersionCalculator.CreateVersion(version.Major, version.Minor, version.Patch, version.Revision, null, source.Metadata);
}
