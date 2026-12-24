// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Line.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

using System;
using System.Globalization;
using NuGet.Versioning;

/// <summary>
/// The part of a version the counter runs inside (plan §3.2): <c>Major.Minor</c> for patch modes,
/// <c>Major.Minor.Patch</c> for revision modes.
/// </summary>
/// <param name="Major">The major number.</param>
/// <param name="Minor">The minor number.</param>
/// <param name="Patch">The patch number for revision lines, otherwise <c>null</c>.</param>
public readonly record struct Line(int Major, int Minor, int? Patch) : IComparable<Line>
{
    /// <summary>Gets a value indicating whether this is a revision line (<c>Major.Minor.Patch</c>).</summary>
    public bool IsRevisionLine => this.Patch.HasValue;

    /// <summary>Compares two lines.</summary>
    /// <param name="left">The left line.</param>
    /// <param name="right">The right line.</param>
    /// <returns>The result.</returns>
    public static bool operator <(Line left, Line right) => left.CompareTo(right) < 0;

    /// <summary>Compares two lines.</summary>
    /// <param name="left">The left line.</param>
    /// <param name="right">The right line.</param>
    /// <returns>The result.</returns>
    public static bool operator >(Line left, Line right) => left.CompareTo(right) > 0;

    /// <summary>Compares two lines.</summary>
    /// <param name="left">The left line.</param>
    /// <param name="right">The right line.</param>
    /// <returns>The result.</returns>
    public static bool operator <=(Line left, Line right) => left.CompareTo(right) <= 0;

    /// <summary>Compares two lines.</summary>
    /// <param name="left">The left line.</param>
    /// <param name="right">The right line.</param>
    /// <returns>The result.</returns>
    public static bool operator >=(Line left, Line right) => left.CompareTo(right) >= 0;

    /// <summary>Gets the line a version belongs to in the given mode.</summary>
    /// <param name="version">The version.</param>
    /// <param name="mode">The mode.</param>
    /// <returns>The line.</returns>
    public static Line Of(NuGetVersion version, VersioningMode mode)
    {
        ArgumentNullException.ThrowIfNull(version);
        return mode == VersioningMode.AutomaticLatestRevision
            ? new Line(version.Major, version.Minor, version.Patch)
            : new Line(version.Major, version.Minor, null);
    }

    /// <summary>Gets the line that a bump starts (plan §3.3).</summary>
    /// <param name="bump">The bump.</param>
    /// <returns>The new line.</returns>
    public Line Bumped(Bump bump) => bump switch
    {
        Bump.Major => new Line(this.Major + 1, 0, this.IsRevisionLine ? 0 : null),
        Bump.Minor => new Line(this.Major, this.Minor + 1, this.IsRevisionLine ? 0 : null),
        Bump.Patch when this.IsRevisionLine => this with { Patch = this.Patch + 1 },
        Bump.None => this,
        _ => throw new VersioningException(VersioningError.OperationNotSupportedForScheme, $"A {bump} bump needs a four-part line."),
    };

    /// <summary>Gets the first version in the line: <c>1.2.0</c>, or <c>1.2.3.0</c> for a revision line.</summary>
    /// <returns>The version.</returns>
    public NuGetVersion ToVersion() => new(this.Major, this.Minor, this.Patch ?? 0, 0);

    /// <summary>Gets a value indicating whether the version is in this line.</summary>
    /// <param name="version">The version.</param>
    /// <returns><c>true</c> if it is.</returns>
    public bool Contains(NuGetVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return version.Major == this.Major && version.Minor == this.Minor && (this.Patch == null || version.Patch == this.Patch);
    }

    /// <inheritdoc/>
    public int CompareTo(Line other)
    {
        var result = this.Major.CompareTo(other.Major);
        if (result != 0)
        {
            return result;
        }

        result = this.Minor.CompareTo(other.Minor);
        return result != 0 ? result : (this.Patch ?? 0).CompareTo(other.Patch ?? 0);
    }

    /// <inheritdoc/>
    public override string ToString() => this.Patch.HasValue
        ? string.Create(CultureInfo.InvariantCulture, $"{this.Major}.{this.Minor}.{this.Patch.Value}")
        : string.Create(CultureInfo.InvariantCulture, $"{this.Major}.{this.Minor}");
}
