// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersionCalculator.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using NuGet.Versioning;

/// <summary>
/// Computes a version the way SPP's <c>PackageVersioner</c> does (implementation plan §5.3). This is a copy, kept in
/// agreement with SPP by <c>Spec/test-vectors.json</c>. Where SPP reads the feed, this reads
/// <c>knownVersions</c>: the versions taken, release tags and pending markers in git (ADR 0024). The patch step of
/// <see cref="VersioningMode.AutomaticLatestPatch"/> (ADR 0023) is SPP's <c>SppPatchStep</c>; the vectors use step 1.
/// </summary>
public static partial class VersionCalculator
{
    /// <summary>The format of <c>{DateTime}</c> and of the timestamp in the default prerelease label.</summary>
    public const string DateTimeFormat = "yyyyMMdd-HHmmss";

    private static readonly string[] VersionFormatNames = ["Major", "Minor", "Patch", "Revision"];
    private static readonly string[] LabelFormatNames = ["Stage", "DateTime", "DateTimeValue", "Prefix", "Postfix", "Metadata", "Parameter"];

    /// <summary>Gets a value indicating whether the mode takes its number from the line's counter.</summary>
    /// <param name="mode">The mode.</param>
    /// <returns><c>true</c> for the automatic modes.</returns>
    public static bool UsesLine(VersioningMode mode) =>
        mode is VersioningMode.AutomaticLatestPatch or VersioningMode.AutomaticLatestRevision;

    /// <summary>
    /// Applies <see cref="VersionInput.ForceVersion"/> and <see cref="VersionInput.VersionFormat"/> the way SPP does,
    /// and returns the mode that is then in effect. A force or format that doesn't produce a valid version is ignored.
    /// </summary>
    /// <param name="input">The input.</param>
    /// <param name="forcedVersion">The forced version, if the force version applies.</param>
    /// <returns>The input to continue with: unchanged, or with the formatted base and <see cref="VersioningMode.NoChange"/>.</returns>
    /// <exception cref="VersioningException">A format contains an unknown placeholder.</exception>
    public static VersionInput ResolveMode(VersionInput input, out NuGetVersion? forcedVersion)
    {
        var baseVersion = input.BaseVersion;
        if (!string.IsNullOrEmpty(input.ForceVersion) && TryFormatVersion(input.ForceVersion, baseVersion, out var forced))
        {
            forcedVersion = forced;
            return input;
        }

        forcedVersion = null;
        if (!string.IsNullOrEmpty(input.VersionFormat) && TryFormatVersion(input.VersionFormat, baseVersion, out var formatted))
        {
            return input with { BaseVersion = formatted, Mode = VersioningMode.NoChange };
        }

        return input;
    }

    /// <summary>Computes the version.</summary>
    /// <param name="input">The input.</param>
    /// <param name="knownVersions">The versions known for the package. Only those in the base's <c>Major.Minor</c> matter.</param>
    /// <param name="buildDateTime">The build time (UTC), used by <c>{DateTime}</c> and the default prerelease label.</param>
    /// <param name="patchStep">
    /// The patch step of <see cref="VersioningMode.AutomaticLatestPatch"/> (ADR 0023): the next patch is the boundary after
    /// the latest, <see cref="PatchSteps.Boundary"/>. 1 (SPP's default) is the latest plus 1. Callers pass the package's
    /// step for <c>three-part</c> only (<see cref="PatchSteps.For"/>): calendar schemes with three parts count in ones.
    /// The other modes ignore it.
    /// </param>
    /// <returns>The version. It may not be a valid NuGet version (see <c>Spec/README.md</c>); callers must validate it.</returns>
    /// <exception cref="VersioningException">A format contains an unknown placeholder.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The patch step isn't 1, 10 or 100.</exception>
    public static NuGetVersion Calculate(VersionInput input, IReadOnlyCollection<NuGetVersion> knownVersions, DateTime buildDateTime, int patchStep = PatchSteps.Default)
    {
        ArgumentNullException.ThrowIfNull(knownVersions);
        if (!PatchSteps.IsValid(patchStep))
        {
            throw new ArgumentOutOfRangeException(nameof(patchStep), patchStep, "The patch step must be 1, 10 or 100.");
        }

        input = ResolveMode(input, out var forcedVersion);
        if (forcedVersion != null)
        {
            return forcedVersion;
        }

        var baseVersion = input.BaseVersion;
        var metadata = !string.IsNullOrEmpty(baseVersion.Metadata) ? baseVersion.Metadata : input.Metadata ?? string.Empty;
        var label = new LabelValues(input, metadata, buildDateTime);
        var versionMetadata = FormatMetadata(input.MetadataFormat, label);
        return input.Mode switch
        {
            VersioningMode.AutomaticLatestPatch => GetAutomaticLatestPatch(input, knownVersions, label, versionMetadata, patchStep),
            VersioningMode.AutomaticLatestRevision => GetAutomaticLatestRevision(input, knownVersions, label, versionMetadata),
            VersioningMode.IncrementPatchIfStableExistForPrerelease => GetIncrementPatchIfStableExists(input, knownVersions, label, versionMetadata),
            VersioningMode.AlwaysIncrementPatch => new NuGetVersion(
                baseVersion.Major,
                baseVersion.Minor,
                baseVersion.Patch + 1,
                input.IsStable ? null : FormatPrerelease(input, label),
                versionMetadata),
            VersioningMode.NoChange => CreateVersion(
                baseVersion.Major,
                baseVersion.Minor,
                baseVersion.Patch,
                baseVersion.Revision,
                input.IsStable ? null : FormatPrerelease(input, label),
                versionMetadata),
            _ => throw new VersioningException(VersioningError.InvalidRequest, $"Unsupported versioning mode: {input.Mode}"),
        };
    }

    /// <summary>
    /// Finds the latest stable version in the base's line, as SPP's <c>LatestPackageVersionCommand</c> does: the same
    /// <c>Major.Minor</c> (and <c>Patch</c>, when <paramref name="includePatch"/>), prereleases excluded.
    /// </summary>
    /// <param name="knownVersions">The known versions.</param>
    /// <param name="baseVersion">The base version.</param>
    /// <param name="includePatch">Whether the patch must match too.</param>
    /// <returns>The latest stable version in the line, or <c>null</c>.</returns>
    public static NuGetVersion? GetLatestStable(IReadOnlyCollection<NuGetVersion> knownVersions, NuGetVersion baseVersion, bool includePatch)
    {
        ArgumentNullException.ThrowIfNull(knownVersions);
        ArgumentNullException.ThrowIfNull(baseVersion);
        NuGetVersion? latest = null;
        foreach (var version in knownVersions)
        {
            if (version.IsPrerelease
                || version.Major != baseVersion.Major
                || version.Minor != baseVersion.Minor
                || (includePatch && version.Patch != baseVersion.Patch))
            {
                continue;
            }

            if (latest == null || VersionComparer.Default.Compare(version, latest) > 0)
            {
                latest = version;
            }
        }

        return latest;
    }

    /// <summary>Creates a four-part version; <paramref name="releaseLabel"/> <c>null</c> means stable.</summary>
    /// <param name="major">The major number.</param>
    /// <param name="minor">The minor number.</param>
    /// <param name="patch">The patch number.</param>
    /// <param name="revision">The revision number.</param>
    /// <param name="releaseLabel">The prerelease label.</param>
    /// <param name="metadata">The metadata.</param>
    /// <returns>The version.</returns>
    internal static NuGetVersion CreateVersion(int major, int minor, int patch, int revision, string? releaseLabel, string? metadata) =>
        releaseLabel == null
            ? new NuGetVersion(major, minor, patch, revision, (IEnumerable<string>?)null, metadata)
            : new NuGetVersion(major, minor, patch, revision, releaseLabel, metadata ?? string.Empty);

    private static NuGetVersion GetAutomaticLatestPatch(VersionInput input, IReadOnlyCollection<NuGetVersion> knownVersions, LabelValues label, string versionMetadata, int patchStep)
    {
        // With nothing in the line yet, the base itself; otherwise the boundary after the latest (latest + 1 with step 1).
        var latest = GetLatestStable(knownVersions, input.BaseVersion, includePatch: false);
        var patch = latest == null ? input.BaseVersion.Patch : PatchSteps.Boundary(latest.Patch, patchStep);
        latest ??= input.BaseVersion;
        return new NuGetVersion(
            latest.Major,
            latest.Minor,
            patch,
            input.IsStable ? null : FormatPrerelease(input, label),
            versionMetadata);
    }

    private static NuGetVersion GetAutomaticLatestRevision(VersionInput input, IReadOnlyCollection<NuGetVersion> knownVersions, LabelValues label, string versionMetadata)
    {
        var latest = GetLatestStable(knownVersions, input.BaseVersion, includePatch: true);
        var increment = latest == null ? 0 : 1;
        latest ??= input.BaseVersion;
        return CreateVersion(
            latest.Major,
            latest.Minor,
            latest.Patch,
            latest.Revision + increment,
            input.IsStable ? null : FormatPrerelease(input, label),
            versionMetadata);
    }

    private static NuGetVersion GetIncrementPatchIfStableExists(VersionInput input, IReadOnlyCollection<NuGetVersion> knownVersions, LabelValues label, string versionMetadata)
    {
        var baseVersion = input.BaseVersion;
        if (input.IsStable)
        {
            return new NuGetVersion(baseVersion.Major, baseVersion.Minor, baseVersion.Patch, (string?)null, versionMetadata);
        }

        // Same check as SPP's PackageExistsCommand: Major.Minor.Patch and release label; revision and metadata ignored.
        var target = new NuGetVersion(baseVersion.Major, baseVersion.Minor, baseVersion.Patch, baseVersion.Release);
        var exists = false;
        foreach (var version in knownVersions)
        {
            if (VersionComparer.Default.Equals(version, target))
            {
                exists = true;
                break;
            }
        }

        return new NuGetVersion(
            baseVersion.Major,
            baseVersion.Minor,
            baseVersion.Patch + (exists ? 1 : 0),
            FormatPrerelease(input, label),
            versionMetadata);
    }

    private static bool TryFormatVersion(string format, NuGetVersion baseVersion, out NuGetVersion version)
    {
        var formatted = Format(format, VersionFormatNames, [baseVersion.Major, baseVersion.Minor, baseVersion.Patch, baseVersion.Revision]);
        return NuGetVersion.TryParse(formatted, out version!);
    }

    private static string FormatMetadata(string? metadataFormat, LabelValues label)
    {
        if (string.IsNullOrEmpty(metadataFormat))
        {
            return label.Metadata;
        }

        return CollapseAndTrim(Format(metadataFormat, LabelFormatNames, label.ToArray()));
    }

    private static string FormatPrerelease(VersionInput input, LabelValues label)
    {
        if (!string.IsNullOrEmpty(input.PrereleaseFormat))
        {
            // SPP doesn't sanitize a formatted label, so invalid characters in e.g. the postfix are kept and the
            // result is rejected by the caller's validation (spec: prerelease-format/postfix-not-sanitized).
            return CollapseAndTrim(Format(input.PrereleaseFormat, LabelFormatNames, label.ToArray()));
        }

        var builder = new StringBuilder();
        if (!string.IsNullOrEmpty(input.Prefix))
        {
            builder.Append(input.Prefix).Append('-');
        }

        builder.Append('u').Append(label.DateTime);
        if (!string.IsNullOrEmpty(input.Stage))
        {
            builder.Append('-').Append(input.Stage);
        }

        if (!string.IsNullOrEmpty(input.Postfix))
        {
            builder.Append('-').Append(input.Postfix);
        }

        return InvalidLabelCharacters().Replace(builder.ToString(), "-").Trim('-');
    }

    private static string Format(string format, ReadOnlySpan<string> names, object?[] values)
    {
        if (!NamedFormat.TryFormat(format, names, values, out var result))
        {
            throw new VersioningException(
                VersioningError.InvalidFormat,
                $"The format '{format}' is invalid. Known placeholders: {string.Join(", ", names.ToArray())}.");
        }

        return result;
    }

    private static string CollapseAndTrim(string value) =>
        DuplicateSeparators().Replace(value, match => match.Value[0].ToString()).Trim('-');

    [GeneratedRegex(@"[^0-9A-Za-z-\.]", RegexOptions.CultureInvariant)]
    private static partial Regex InvalidLabelCharacters();

    [GeneratedRegex(@"\.\.+|\-\-+", RegexOptions.CultureInvariant)]
    private static partial Regex DuplicateSeparators();

    private readonly struct LabelValues(VersionInput input, string metadata, DateTime buildDateTime)
    {
        public string DateTime { get; } = buildDateTime.ToString(DateTimeFormat, CultureInfo.InvariantCulture);

        public string Metadata { get; } = metadata;

        public object?[] ToArray() =>
            [input.Stage, this.DateTime, buildDateTime, input.Prefix, input.Postfix, this.Metadata, input.Parameter ?? string.Empty];
    }
}
