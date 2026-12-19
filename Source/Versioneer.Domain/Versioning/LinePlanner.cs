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
/// Applies the current-line and bump rules (plan §3.3, ADR 0002, <c>Spec/bump-vectors.json</c>): which line a request
/// counts in, which base version it starts from, and whether it moves the package's current line.
/// </summary>
public static class LinePlanner
{
    /// <summary>
    /// Without an expected feed, a repeated bump of the same kind within this time of the last one continues its line
    /// instead of bumping again.
    /// </summary>
    public static readonly TimeSpan RetriedBumpWindow = TimeSpan.FromHours(24);

    /// <summary>
    /// Gets a value indicating whether a request repeats the bump that created the current line. If so, the caller
    /// checks whether anything in that line has been seen on a feed (or, without a feed, whether the bump is within
    /// <see cref="RetriedBumpWindow"/>), and passes the answer to <see cref="Plan"/>.
    /// </summary>
    /// <param name="mode">The mode in effect.</param>
    /// <param name="currentLine">The package's current line.</param>
    /// <param name="lastBump">The package's last bump.</param>
    /// <param name="bump">The requested bump.</param>
    /// <returns><c>true</c> if the request repeats the last bump.</returns>
    public static bool IsRepeatedBump(VersioningMode mode, Line? currentLine, LastBump? lastBump, Bump bump) =>
        bump != Bump.None
        && VersionCalculator.UsesLine(mode)
        && lastBump != null
        && lastBump.Kind == bump
        && currentLine.HasValue
        && currentLine.Value.For(mode) == lastBump.Line.For(mode);

    /// <summary>Plans a request.</summary>
    /// <param name="mode">The counting mode of the package's scheme (<see cref="VersioningScheme.CountingMode"/>).</param>
    /// <param name="currentLine">The package's current line, if it has one.</param>
    /// <param name="lastBump">The package's last bump.</param>
    /// <param name="baseVersion">The base version sent by the client, if any.</param>
    /// <param name="bump">The requested bump.</param>
    /// <param name="isStable">Whether this is a stable build.</param>
    /// <param name="continueRepeatedBump">
    /// <c>true</c> if the request repeats the last bump (<see cref="IsRepeatedBump"/>) and nothing in the current line
    /// has been seen yet, so the bump continues the current line.
    /// </param>
    /// <param name="now">The current time (UTC, database clock).</param>
    /// <returns>The plan.</returns>
    /// <exception cref="VersioningException">The request can't be served.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The mode isn't an automatic mode.</exception>
    public static LinePlan Plan(
        VersioningMode mode,
        Line? currentLine,
        LastBump? lastBump,
        NuGetVersion? baseVersion,
        Bump bump,
        bool isStable,
        bool continueRepeatedBump,
        DateTime now)
    {
        if (!VersionCalculator.UsesLine(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Only the automatic modes have a line.");
        }

        if (bump == Bump.Patch && mode == VersioningMode.AutomaticLatestPatch)
        {
            throw new VersioningException(
                VersioningError.OperationNotSupportedForScheme,
                "A patch bump needs the four-part scheme. In three-part every stable build already gets a new patch.");
        }

        var current = currentLine?.For(mode);
        Line? baseLine = baseVersion != null ? Line.Of(baseVersion, mode) : null;
        if (current == null && baseLine == null)
        {
            throw new VersioningException(
                VersioningError.BaseRequired,
                "The package has no current line yet, so the first request must send a base version.");
        }

        Line target;
        NuGetVersion effectiveBase;
        if (bump != Bump.None)
        {
            // A bump applies to the current line, not to a lower base sent by the client.
            var start = current == null ? baseLine!.Value : baseLine == null ? current.Value : Max(current.Value, baseLine.Value);
            target = continueRepeatedBump && current.HasValue ? current.Value : start.Bumped(bump);
            effectiveBase = WithMetadata(target.ToVersion(), baseVersion);
        }
        else if (baseLine.HasValue)
        {
            // A base above the line moves it up; a base below it is a maintenance build and leaves it alone.
            target = baseLine.Value;
            effectiveBase = baseVersion!;
        }
        else
        {
            target = current!.Value;
            effectiveBase = target.ToVersion();
        }

        // Prereleases, with or without a bump, never move the line.
        var lineMoved = isStable && (current == null || target > current.Value);
        var newLastBump = lineMoved && bump != Bump.None ? new LastBump(bump, target, now) : lastBump;
        return new LinePlan(effectiveBase, target, isStable, lineMoved ? target : current, lineMoved, newLastBump);
    }

    /// <summary>
    /// Plans a stable request with a lease whose release base is set (ADR 0022): the bump applies to the release base,
    /// the highest stable version on the build's history, not to the package's current line, and the repeated-bump rule
    /// doesn't apply. <see cref="Bump.None"/> stays in the base's line (the next patch in three-part, the next revision
    /// in four-part); <see cref="Bump.Patch"/> is the next patch line in four-part (the caller passes
    /// <see cref="Bump.None"/> for it in three-part); <see cref="Bump.Minor"/> and <see cref="Bump.Major"/> start their
    /// lines.
    /// </summary>
    /// <param name="mode">The counting mode of the package's scheme (<see cref="VersioningScheme.CountingMode"/>).</param>
    /// <param name="currentLine">The package's current line, if it has one.</param>
    /// <param name="lastBump">The package's last bump.</param>
    /// <param name="releaseBase">The release base.</param>
    /// <param name="bump">The requested bump.</param>
    /// <param name="now">The current time (UTC, database clock).</param>
    /// <returns>The plan; the current line moves when the target line is above it.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The mode isn't an automatic mode.</exception>
    public static LinePlan PlanFromRelease(VersioningMode mode, Line? currentLine, LastBump? lastBump, NuGetVersion releaseBase, Bump bump, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(releaseBase);
        if (!VersionCalculator.UsesLine(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Only the automatic modes have a line.");
        }

        var baseLine = Line.Of(releaseBase, mode);
        var target = bump == Bump.Patch && !baseLine.IsRevisionLine ? baseLine : baseLine.Bumped(bump);
        var current = currentLine?.For(mode);
        var lineMoved = current == null || target > current.Value;
        var newLastBump = lineMoved && bump != Bump.None ? new LastBump(bump, target, now) : lastBump;
        return new LinePlan(target.ToVersion(), target, true, lineMoved ? target : current, lineMoved, newLastBump);
    }

    private static Line Max(Line left, Line right) => left >= right ? left : right;

    private static NuGetVersion WithMetadata(NuGetVersion version, NuGetVersion? source) =>
        source == null || string.IsNullOrEmpty(source.Metadata)
            ? version
            : VersionCalculator.CreateVersion(version.Major, version.Minor, version.Patch, version.Revision, null, source.Metadata);
}
