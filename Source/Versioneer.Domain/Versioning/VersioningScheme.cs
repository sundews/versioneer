// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersioningScheme.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Versioneer.Domain.Ecosystems;

/// <summary>
/// A package's versioning scheme (plan §3.2, ADR 0010): the shape of its versions, what a line is, and which operations
/// exist. Written as <c>three-part</c>, <c>four-part</c> or <c>calendar:&lt;pattern&gt;</c>.
/// </summary>
public sealed record VersioningScheme
{
    /// <summary>The name of the three-part scheme.</summary>
    public const string ThreePartName = "three-part";

    /// <summary>The name of the four-part scheme.</summary>
    public const string FourPartName = "four-part";

    /// <summary>The prefix of calendar schemes.</summary>
    public const string CalendarPrefix = "calendar:";

    private static readonly Bump[] ThreePartBumps = [Bump.Minor, Bump.Major];
    private static readonly Bump[] FourPartBumps = [Bump.Patch, Bump.Minor, Bump.Major];

    private VersioningScheme(SchemeKind kind, CalendarPattern? pattern)
    {
        this.Kind = kind;
        this.Pattern = pattern;
    }

    /// <summary>Gets <c>Major.Minor.Patch</c>, counted in the patch.</summary>
    public static VersioningScheme ThreePart { get; } = new(SchemeKind.ThreePart, null);

    /// <summary>Gets <c>Major.Minor.Patch.Revision</c>, counted in the revision.</summary>
    public static VersioningScheme FourPart { get; } = new(SchemeKind.FourPart, null);

    /// <summary>Gets the kind of scheme.</summary>
    public SchemeKind Kind { get; }

    /// <summary>Gets the calendar pattern, for <see cref="SchemeKind.Calendar"/>.</summary>
    public CalendarPattern? Pattern { get; }

    /// <summary>Gets the scheme's name, e.g. <c>three-part</c> or <c>calendar:YYYY.MM.N</c>.</summary>
    public string Name => this.Kind switch
    {
        SchemeKind.ThreePart => ThreePartName,
        SchemeKind.FourPart => FourPartName,
        _ => CalendarPrefix + this.Pattern,
    };

    /// <summary>Gets the number of parts in a version: 3 or 4.</summary>
    public int PartCount => this.Kind switch
    {
        SchemeKind.ThreePart => 3,
        SchemeKind.FourPart => 4,
        _ => this.Pattern!.PartCount,
    };

    /// <summary>
    /// Gets SPP's mode that counts inside a line of this scheme: <see cref="VersioningMode.AutomaticLatestPatch"/> for
    /// three parts, <see cref="VersioningMode.AutomaticLatestRevision"/> for four.
    /// </summary>
    public VersioningMode CountingMode => this.PartCount == 3 ? VersioningMode.AutomaticLatestPatch : VersioningMode.AutomaticLatestRevision;

    /// <summary>Gets the bumps the scheme has. Calendar schemes have none: their line moves with the date.</summary>
    public IReadOnlyList<Bump> Bumps => this.Kind switch
    {
        SchemeKind.ThreePart => ThreePartBumps,
        SchemeKind.FourPart => FourPartBumps,
        _ => [],
    };

    /// <summary>Gets a value indicating whether the line comes from the build (its release base, bump and configured base) rather than the date.</summary>
    public bool ManualLine => this.Kind != SchemeKind.Calendar;

    /// <summary>Parses a scheme name.</summary>
    /// <param name="value">The value, e.g. <c>three-part</c> or <c>calendar:YYYY.MM.N</c>. Case-insensitive.</param>
    /// <param name="scheme">The scheme.</param>
    /// <param name="error">Why the value isn't a scheme.</param>
    /// <returns><c>true</c> if the value is a scheme.</returns>
    public static bool TryParse([NotNullWhen(true)] string? value, [NotNullWhen(true)] out VersioningScheme? scheme, [NotNullWhen(false)] out string? error)
    {
        scheme = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            error = "The scheme is empty.";
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Equals(ThreePartName, StringComparison.OrdinalIgnoreCase))
        {
            scheme = ThreePart;
            error = null;
            return true;
        }

        if (trimmed.Equals(FourPartName, StringComparison.OrdinalIgnoreCase))
        {
            scheme = FourPart;
            error = null;
            return true;
        }

        if (trimmed.StartsWith(CalendarPrefix, StringComparison.OrdinalIgnoreCase))
        {
            if (!CalendarPattern.TryParse(trimmed[CalendarPrefix.Length..], out var pattern, out error))
            {
                return false;
            }

            scheme = new VersioningScheme(SchemeKind.Calendar, pattern);
            return true;
        }

        error = $"'{value}' isn't a scheme. Use {ThreePartName}, {FourPartName} or {CalendarPrefix}<pattern>, e.g. {CalendarPrefix}YYYY.MM.N.";
        return false;
    }

    /// <summary>Parses a scheme name.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The scheme.</returns>
    /// <exception cref="FormatException">The value isn't a scheme.</exception>
    public static VersioningScheme Parse(string value) =>
        TryParse(value, out var scheme, out var error) ? scheme : throw new FormatException(error);

    /// <summary>Parses a scheme name for an ecosystem.</summary>
    /// <param name="value">The value. Case-insensitive.</param>
    /// <param name="ecosystem">The ecosystem.</param>
    /// <returns>The scheme.</returns>
    /// <exception cref="VersioningException">
    /// The value isn't a scheme (<see cref="VersioningError.InvalidRequest"/>), or the ecosystem doesn't support it
    /// (<see cref="VersioningError.SchemeNotSupportedForEcosystem"/>).
    /// </exception>
    public static VersioningScheme ParseFor(string value, IEcosystem ecosystem)
    {
        ArgumentNullException.ThrowIfNull(ecosystem);
        if (!TryParse(value, out var scheme, out var error))
        {
            throw new VersioningException(VersioningError.InvalidRequest, error);
        }

        if (!ecosystem.SupportsScheme(scheme))
        {
            throw new VersioningException(
                VersioningError.SchemeNotSupportedForEcosystem,
                $"{ecosystem.Name} doesn't support {scheme}: its versions have exactly three parts.");
        }

        return scheme;
    }

    /// <summary>Gets the line a version belongs to in this scheme.</summary>
    /// <param name="version">The version.</param>
    /// <returns>The line.</returns>
    public Line LineOf(NuGet.Versioning.NuGetVersion version) => Line.Of(version, this.CountingMode);

    /// <summary>
    /// Gets a value indicating whether a stable version has this scheme's shape: no revision for three parts; for
    /// calendar schemes, date parts that are a real date.
    /// </summary>
    /// <param name="version">The version.</param>
    /// <returns><c>true</c> if it fits.</returns>
    public bool Fits(NuGet.Versioning.NuGetVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return this.Kind switch
        {
            SchemeKind.ThreePart => version.Revision == 0,
            SchemeKind.FourPart => true,
            _ => this.Pattern!.Fits(version),
        };
    }

    /// <inheritdoc/>
    public override string ToString() => this.Name;

    /// <inheritdoc/>
    public bool Equals(VersioningScheme? other) =>
        other is not null && this.Kind == other.Kind && Equals(this.Pattern, other.Pattern);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(this.Kind, this.Pattern);
}
