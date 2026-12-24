// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseRules.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

using System;
using System.Collections.Generic;
using System.Linq;
using NuGet.Versioning;

/// <summary>
/// The release rules of ADR 0022 and ADR 0023 as pure checks over the versions a package has taken: the out-of-order
/// rule, the hotfix rules and the rule for a build without a release on its history. <see cref="ReleaseNumbering"/>
/// calls them with the versions of the release tags and pending markers in git (ADR 0024). Each refusal is a
/// <see cref="VersioningException"/>; the ways out it names come from <see cref="ReleaseRemedies"/>.
/// </summary>
public static class ReleaseRules
{
    /// <summary>
    /// Refuses a version that would continue a line another history continued already (ADR 0022): a stable version in
    /// the target's <c>Major.Minor</c> above the release base can't be on the build's history, since the base is the
    /// highest stable version on it. Hotfixes of the base, in its room, don't count (ADR 0023): main continues above
    /// them. With patch step 1 the room is empty.
    /// </summary>
    /// <param name="subject">The package, named in the message.</param>
    /// <param name="target">The line the version is in.</param>
    /// <param name="releaseBase">The release base.</param>
    /// <param name="step">The patch step that applies (<see cref="PatchSteps.For"/>).</param>
    /// <param name="taken">The stable versions taken; prereleases and versions outside the target's <c>Major.Minor</c> are ignored.</param>
    /// <exception cref="VersioningException"><see cref="VersioningError.OutOfOrder"/>.</exception>
    public static void CheckInOrder(string subject, Line target, NuGetVersion releaseBase, int step, IEnumerable<NuGetVersion> taken)
    {
        ArgumentNullException.ThrowIfNull(releaseBase);
        ArgumentNullException.ThrowIfNull(taken);
        var above = taken
            .Where(x => !x.IsPrerelease && x.Major == target.Major && x.Minor == target.Minor)
            .Where(x => VersionComparer.Version.Compare(x, releaseBase) > 0 && !PatchSteps.IsInRoom(x, releaseBase, step))
            .Order(VersionComparer.Version)
            .ToList();
        if (above.Count > 0)
        {
            var listed = string.Join(", ", above.Take(5).Select(x => x.ToNormalizedString())) + (above.Count > 5 ? " and more" : string.Empty);
            throw new VersioningException(
                VersioningError.OutOfOrder,
                $"{subject} has {listed} in line {target.Major}.{target.Minor}, above the release base {releaseBase.ToNormalizedString()}: another history continued that line, so this build would release out of order. Build from a commit that contains them, or bump to a new line.");
        }
    }

    /// <summary>Refuses a stable hotfix in a scheme whose line follows the date (ADR 0023): it has no room for hotfixes.</summary>
    /// <param name="subject">The package, named in the message.</param>
    /// <param name="scheme">The scheme.</param>
    /// <exception cref="VersioningException"><see cref="VersioningError.HotfixNotAllowed"/> for a calendar scheme.</exception>
    public static void CheckHotfixLine(string subject, VersioningScheme scheme)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        if (!scheme.ManualLine)
        {
            throw new VersioningException(VersioningError.HotfixNotAllowed, $"{subject} uses {scheme}, whose line follows the date: it has no room for hotfixes.");
        }
    }

    /// <summary>
    /// Checks that a hotfix of the release base can be made (ADR 0023): the patch step leaves room, and the build
    /// doesn't ask for a new line, since a hotfix can only be a patch.
    /// </summary>
    /// <param name="subject">The package, named in the message.</param>
    /// <param name="scheme">The scheme.</param>
    /// <param name="step">The patch step that applies (<see cref="PatchSteps.For"/>).</param>
    /// <param name="releaseBase">The release base.</param>
    /// <param name="bump">The bump, after a patch bump became none in <c>three-part</c>.</param>
    /// <param name="remedies">The ways out to name.</param>
    /// <exception cref="VersioningException"><see cref="VersioningError.HotfixNotAllowed"/>.</exception>
    public static void CheckHotfix(string subject, VersioningScheme scheme, int step, NuGetVersion releaseBase, Bump bump, ReleaseRemedies remedies)
    {
        ArgumentNullException.ThrowIfNull(releaseBase);
        ArgumentNullException.ThrowIfNull(remedies);
        if (step == PatchSteps.Default)
        {
            throw new VersioningException(
                VersioningError.HotfixNotAllowed,
                $"{subject} counts {scheme} patches in steps of 1, which leaves no room for a hotfix of {releaseBase.ToNormalizedString()}. Release an ordinary patch from main, or {remedies.PatchStep}.");
        }

        if (bump is Bump.Minor or Bump.Major)
        {
            throw new VersioningException(
                VersioningError.HotfixNotAllowed,
                $"A hotfix can only be a patch: this build is a hotfix of {releaseBase.ToNormalizedString()} but asks for a {bump.ToString().ToLowerInvariant()} bump. Release the new line from main, or leave the bump out (the version analysis can run with sva --max-bump patch). If this build continues the line (it is main), prepare it with vnr prepare --hotfix false to bump to a new line.");
        }
    }

    /// <summary>
    /// Decides the first part of a prerelease that names a hotfix base (ADR 0023): the scheme must be
    /// <c>three-part</c> and the patch step must leave room (<see cref="VersioningError.HotfixNotAllowed"/> otherwise). A
    /// minor or major bump, or a configured base in a line above the hotfix base's, isn't refused: the prerelease is an
    /// ordinary preview of the new line (stable refuses, prereleases are previews). The room is checked by
    /// <see cref="CheckHotfixRoom"/>; <see cref="CheckHotfixPreview"/> does both.
    /// </summary>
    /// <param name="subject">The package, named in the message.</param>
    /// <param name="scheme">The scheme.</param>
    /// <param name="step">The patch step that applies (<see cref="PatchSteps.For"/>).</param>
    /// <param name="hotfixBase">The hotfix base.</param>
    /// <param name="baseVersion">The configured base, if any.</param>
    /// <param name="bump">The bump.</param>
    /// <param name="remedies">The ways out to name.</param>
    /// <returns><c>true</c> if the prerelease may preview a hotfix, subject to its room; <c>false</c> for an ordinary preview.</returns>
    /// <exception cref="VersioningException"><see cref="VersioningError.HotfixNotAllowed"/>.</exception>
    public static bool IsHotfixPreviewCandidate(string subject, VersioningScheme scheme, int step, NuGetVersion hotfixBase, NuGetVersion? baseVersion, Bump bump, ReleaseRemedies remedies)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        ArgumentNullException.ThrowIfNull(hotfixBase);
        ArgumentNullException.ThrowIfNull(remedies);
        var name = hotfixBase.ToNormalizedString();
        if (scheme.Kind != SchemeKind.ThreePart)
        {
            throw new VersioningException(VersioningError.HotfixNotAllowed, $"{subject} uses {scheme}, which has no room for hotfixes: only {VersioningScheme.ThreePartName} counts patches in steps. Build the prerelease with --hotfix false.");
        }

        if (step == PatchSteps.Default)
        {
            throw new VersioningException(
                VersioningError.HotfixNotAllowed,
                $"{subject} counts {scheme} patches in steps of 1, which leaves no room for a hotfix of {name}. Build the prerelease with --hotfix false, or {remedies.PatchStep}.");
        }

        var mode = scheme.CountingMode;
        return bump is not (Bump.Minor or Bump.Major) && (baseVersion == null || Line.Of(baseVersion, mode) <= Line.Of(hotfixBase, mode));
    }

    /// <summary>
    /// Decides a prerelease that names a hotfix base (ADR 0023): <see cref="IsHotfixPreviewCandidate"/>, then
    /// <see cref="CheckHotfixRoom"/>. It doesn't ask whether the base is a known version: a hotfix base
    /// always comes from a release tag or a pending marker.
    /// </summary>
    /// <param name="subject">The package, named in the message.</param>
    /// <param name="scheme">The scheme.</param>
    /// <param name="step">The patch step that applies (<see cref="PatchSteps.For"/>).</param>
    /// <param name="hotfixBase">The hotfix base.</param>
    /// <param name="baseVersion">The configured base, if any.</param>
    /// <param name="bump">The bump.</param>
    /// <param name="known">The versions taken; only stable versions in the base's room count.</param>
    /// <param name="remedies">The ways out to name.</param>
    /// <returns><c>true</c> for a hotfix preview, <c>false</c> for an ordinary preview.</returns>
    /// <exception cref="VersioningException">
    /// <see cref="VersioningError.HotfixNotAllowed"/>, <see cref="VersioningError.HotfixRoomFull"/> or <see cref="VersioningError.HotfixRoomTaken"/>.
    /// </exception>
    public static bool CheckHotfixPreview(string subject, VersioningScheme scheme, int step, NuGetVersion hotfixBase, NuGetVersion? baseVersion, Bump bump, IEnumerable<NuGetVersion> known, ReleaseRemedies remedies)
    {
        if (!IsHotfixPreviewCandidate(subject, scheme, step, hotfixBase, baseVersion, bump, remedies))
        {
            return false;
        }

        CheckHotfixRoom(subject, hotfixBase, step, true, known, remedies);
        return true;
    }

    /// <summary>
    /// Refuses a hotfix when the release base's room is full, or already holds a stable version (ADR 0023): that is another hotfix of the same release, from a history that doesn't contain this build.
    /// Prereleases in the room don't count.
    /// </summary>
    /// <param name="subject">The package, named in the message.</param>
    /// <param name="releaseBase">The release base.</param>
    /// <param name="step">The patch step that applies (<see cref="PatchSteps.For"/>).</param>
    /// <param name="preview">Whether the build is a prerelease (a hotfix preview).</param>
    /// <param name="known">The versions taken; only stable versions in the base's room count.</param>
    /// <param name="remedies">The ways out to name.</param>
    /// <exception cref="VersioningException"><see cref="VersioningError.HotfixRoomFull"/> or <see cref="VersioningError.HotfixRoomTaken"/>.</exception>
    public static void CheckHotfixRoom(string subject, NuGetVersion releaseBase, int step, bool preview, IEnumerable<NuGetVersion> known, ReleaseRemedies remedies)
    {
        ArgumentNullException.ThrowIfNull(releaseBase);
        ArgumentNullException.ThrowIfNull(known);
        ArgumentNullException.ThrowIfNull(remedies);
        var name = releaseBase.ToNormalizedString();
        var wayOut = preview
            ? $"If this build isn't a hotfix, {remedies.NotHotfixPreview}."
            : $"If this build is main, merge the history that released above {name}, or {remedies.NotHotfix}.";
        var boundary = PatchSteps.Boundary(releaseBase.Patch, step);
        if (PatchSteps.IsRoomFull(releaseBase, step))
        {
            throw new VersioningException(
                VersioningError.HotfixRoomFull,
                $"The room of {name} is full: its next patch, {releaseBase.Major}.{releaseBase.Minor}.{boundary}, is the next ordinary patch with step {step}. Release an ordinary patch or a minor from main instead. {wayOut}");
        }

        var taken = known.Where(x => !x.IsPrerelease && PatchSteps.IsInRoom(x, releaseBase, step)).Distinct(VersionComparer.Version).Order(VersionComparer.Version).ToList();
        if (taken.Count > 0)
        {
            var listed = string.Join(", ", taken.Take(5).Select(x => x.ToNormalizedString())) + (taken.Count > 5 ? " and more" : string.Empty);
            throw new VersioningException(
                VersioningError.HotfixRoomTaken,
                $"{subject} has {listed} in the room of {name} ({releaseBase.Major}.{releaseBase.Minor}.{releaseBase.Patch + 1} to {releaseBase.Major}.{releaseBase.Minor}.{boundary - 1}): another hotfix of {name} was released from a history that doesn't contain this build. Build the hotfix from a commit that contains {listed}, or release an ordinary patch or a minor from main. {wayOut}");
        }
    }

    /// <summary>A build without a release base on its history may only release when the package has no stable release (ADR 0022).</summary>
    /// <param name="subject">The package, named in the message.</param>
    /// <param name="hasStableRelease">Whether the package has a stable release, on any history.</param>
    /// <param name="remedy">What to do, completing "… none is in this commit's history: {remedy}." (<see cref="ReleaseRemedies.NoRelease"/>).</param>
    /// <exception cref="VersioningException"><see cref="VersioningError.OutOfOrder"/>.</exception>
    public static void CheckNoRelease(string subject, bool hasStableRelease, string remedy)
    {
        if (hasStableRelease)
        {
            throw new VersioningException(
                VersioningError.OutOfOrder,
                $"{subject} has releases but none is in this commit's history: {remedy}.");
        }
    }
}
