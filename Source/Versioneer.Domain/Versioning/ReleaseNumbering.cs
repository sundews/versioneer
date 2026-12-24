// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseNumbering.cs" company="Sundews">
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
/// Numbers a build from its release base, the highest stable version on its history (ADR 0022, ADR 0023), and the
/// versions taken: the release tags and pending markers in git (ADR 0024). A prerelease's label time comes from the
/// clock alone, so two previews of a line in the same second get the same label.
/// </summary>
public static class ReleaseNumbering
{
    /// <summary>Gets the next version.</summary>
    /// <param name="input">The input.</param>
    /// <returns>The result.</returns>
    /// <exception cref="VersioningException">The build can't be numbered; the error says why.</exception>
    public static ReleaseNumberingResult Next(ReleaseNumberingInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Scheme);
        ArgumentNullException.ThrowIfNull(input.Taken);
        ArgumentNullException.ThrowIfNull(input.Ecosystem);
        if (input.IsStable && !string.IsNullOrWhiteSpace(input.ForceVersion))
        {
            return Forced(input);
        }

        var remedies = input.Remedies ?? ReleaseRemedies.Client;
        var scheme = input.Scheme;
        var mode = scheme.CountingMode;
        var step = input.PatchStep;
        var now = input.UtcNow;
        var taken = input.Taken.Select(x => x.Version).Where(x => !x.IsPrerelease).ToList();
        var releaseBase = input.ReleaseBase;

        // In three-part every stable build gets the next patch anyway, so a patch bump is none there, whichever way
        // the build goes.
        var bump = input.Bump == Bump.Patch && scheme.ManualLine && mode == VersioningMode.AutomaticLatestPatch ? Bump.None : input.Bump;
        var hotfix = false;
        LinePlan? plan = null;
        if (!scheme.ManualLine)
        {
            // A line that follows the date ignores the bump and the configured base (the caller logs that).
            if (input.Hotfix && input.IsStable)
            {
                ReleaseRules.CheckHotfixLine(input.Subject, scheme);
            }
            else if (input.Hotfix && releaseBase != null)
            {
                // Refuses: only three-part has room for hotfixes.
                _ = ReleaseRules.IsHotfixPreviewCandidate(input.Subject, scheme, step, releaseBase, input.ConfiguredBase, bump, remedies);
            }

            plan = LinePlanner.Plan(mode, scheme.Pattern!.LineAt(now).ToVersion(), Bump.None);
        }
        else if (releaseBase != null && input.Hotfix)
        {
            if (input.IsStable)
            {
                ReleaseRules.CheckHotfix(input.Subject, scheme, step, releaseBase, bump, remedies);
                plan = LinePlanner.PlanFromRelease(mode, releaseBase, Bump.None);
                ReleaseRules.CheckHotfixRoom(input.Subject, releaseBase, step, false, taken, remedies);
                hotfix = true;
            }
            else if (ReleaseRules.CheckHotfixPreview(input.Subject, scheme, step, releaseBase, input.ConfiguredBase, bump, taken, remedies))
            {
                plan = new LinePlan(releaseBase, Line.Of(releaseBase, mode));
                hotfix = true;
            }
        }
        else if (releaseBase == null && input.Hotfix && input.IsStable)
        {
            throw new VersioningException(
                VersioningError.HotfixNotAllowed,
                $"A hotfix needs a release base, and {input.Subject} has no release tag or pending marker on this commit's history.");
        }

        if (plan == null && releaseBase != null)
        {
            plan = LinePlanner.PlanFromRelease(mode, releaseBase, bump);
            if (input.IsStable)
            {
                ReleaseRules.CheckInOrder(input.Subject, plan.TargetLine, releaseBase, step, taken);
            }
        }
        else if (plan == null)
        {
            // A prerelease never refuses; the caller logs that releases exist on other histories.
            if (input.IsStable)
            {
                ReleaseRules.CheckNoRelease(input.Subject, taken.Count > 0, remedies.NoRelease);
            }

            plan = LinePlanner.Plan(mode, input.ConfiguredBase, bump);
        }

        var known = taken.Where(x => x.Major == plan.BaseVersion.Major && x.Minor == plan.BaseVersion.Minor).ToList();
        if (releaseBase != null && plan.TargetLine.Contains(releaseBase))
        {
            // The release base may not be among the taken versions; the next version in its line is above it either way.
            known.Add(releaseBase);
        }

        var versionInput = new VersionInput(
            hotfix ? VersioningMode.AlwaysIncrementPatch : mode,
            hotfix ? releaseBase! : plan.BaseVersion,
            input.IsStable,
            input.Stage,
            input.PrereleaseFormat,
            input.Prefix,
            input.Postfix,
            input.Metadata,
            input.MetadataFormat,
            input.Parameter);
        var version = VersionCalculator.Calculate(versionInput, known, TruncateToSeconds(now), step);
        var fullVersion = version.ToFullString();
        if (!input.Ecosystem.IsValidVersion(fullVersion))
        {
            throw new VersioningException(
                VersioningError.InvalidVersion,
                $"'{fullVersion}' isn't a valid {input.Ecosystem.Name} version. Check the prerelease format and postfix for invalid characters.");
        }

        return new ReleaseNumberingResult(version, plan.TargetLine, hotfix, false);
    }

    /// <summary>Checks a forced version: a stable version of the ecosystem that fits the scheme and isn't taken.</summary>
    private static ReleaseNumberingResult Forced(ReleaseNumberingInput input)
    {
        var value = input.ForceVersion!.Trim();
        if (!NuGetVersion.TryParse(value, out var version))
        {
            throw new VersioningException(VersioningError.InvalidRequest, $"The forced version '{value}' isn't a version.");
        }

        if (version.IsPrerelease)
        {
            throw new VersioningException(VersioningError.InvalidRequest, $"The forced version '{value}' is a prerelease: only stable versions are forced. Prereleases are previews and don't count.");
        }

        if (!string.IsNullOrEmpty(input.Metadata) && !version.HasMetadata)
        {
            version = VersionCalculator.CreateVersion(version.Major, version.Minor, version.Patch, version.Revision, null, input.Metadata);
        }

        var fullVersion = version.ToFullString();
        if (!input.Ecosystem.IsValidVersion(fullVersion))
        {
            throw new VersioningException(VersioningError.InvalidVersion, $"'{fullVersion}' isn't a valid {input.Ecosystem.Name} version.");
        }

        var scheme = input.Scheme;
        if (!scheme.Fits(version))
        {
            throw new VersioningException(VersioningError.VersionNotInScheme, $"{version.ToNormalizedString()} doesn't fit {input.Subject}'s scheme {scheme}.");
        }

        var line = scheme.LineOf(version);
        if (!scheme.ManualLine && line > scheme.Pattern!.LineAt(input.UtcNow))
        {
            throw new VersioningException(VersioningError.VersionNotInScheme, $"{version.ToNormalizedString()} is in a future period of {scheme}.");
        }

        if (input.Taken.Any(x => VersionComparer.Version.Equals(x.Version, version)))
        {
            throw new VersioningException(VersioningError.VersionExists, $"{version.ToNormalizedString()} already exists for {input.Subject}.");
        }

        return new ReleaseNumberingResult(version, line, false, true);
    }

    private static DateTime TruncateToSeconds(DateTime value)
    {
        var utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value;
        return new DateTime(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);
    }
}
