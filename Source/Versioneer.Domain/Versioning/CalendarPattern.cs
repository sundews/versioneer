// --------------------------------------------------------------------------------------------------------------------
// <copyright file="CalendarPattern.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using NuGet.Versioning;

/// <summary>
/// The pattern of a calendar scheme (ADR 0010): a year (<c>YYYY</c> or <c>YY</c>), then <c>MM</c>, <c>MM.DD</c> or
/// <c>MMDD</c>, then the counter <c>N</c>. Three or four parts, e.g. <c>YYYY.MM.N</c>, <c>YY.MMDD.N</c>,
/// <c>YYYY.MM.DD.N</c>. Numbers are never zero-padded. The period comes from the database clock in UTC.
/// </summary>
public sealed class CalendarPattern : IEquatable<CalendarPattern>
{
    private const int TwoDigitYearBase = 2000;
    private readonly Part[] parts;

    private CalendarPattern(Part[] parts)
    {
        this.parts = parts;
    }

    private enum Part
    {
        Year,
        ShortYear,
        Month,
        MonthDay,
        Day,
        Counter,
    }

    /// <summary>Gets the number of parts in a version: 3 or 4.</summary>
    public int PartCount => this.parts.Length;

    /// <summary>Parses a pattern, e.g. <c>YYYY.MM.N</c>. Case-insensitive.</summary>
    /// <param name="value">The value.</param>
    /// <param name="pattern">The pattern.</param>
    /// <param name="error">Why the value isn't a pattern.</param>
    /// <returns><c>true</c> if the value is a pattern.</returns>
    public static bool TryParse(string? value, [NotNullWhen(true)] out CalendarPattern? pattern, [NotNullWhen(false)] out string? error)
    {
        pattern = null;
        const string Allowed = "Use a year (YYYY or YY), then MM, MM.DD or MMDD, then N, e.g. YYYY.MM.N or YYYY.MM.DD.N.";
        if (string.IsNullOrWhiteSpace(value))
        {
            error = "The calendar pattern is empty. " + Allowed;
            return false;
        }

        var tokens = value.Split('.');
        var parts = new Part[tokens.Length];
        for (var index = 0; index < tokens.Length; index++)
        {
            Part? part = tokens[index].ToUpperInvariant() switch
            {
                "YYYY" => Part.Year,
                "YY" => Part.ShortYear,
                "MM" => Part.Month,
                "MMDD" => Part.MonthDay,
                "DD" => Part.Day,
                "N" => Part.Counter,
                _ => null,
            };
            if (part == null)
            {
                error = $"'{tokens[index]}' isn't a calendar part. " + Allowed;
                return false;
            }

            parts[index] = part.Value;
        }

        var valid = parts switch
        {
            [Part.Year or Part.ShortYear, Part.Month or Part.MonthDay, Part.Counter] => true,
            [Part.Year or Part.ShortYear, Part.Month, Part.Day, Part.Counter] => true,
            _ => false,
        };
        if (!valid)
        {
            error = $"'{value}' isn't a valid calendar pattern. " + Allowed;
            return false;
        }

        pattern = new CalendarPattern(parts);
        error = null;
        return true;
    }

    /// <summary>Gets the period that contains a point in time, e.g. <c>2026.11</c> for <c>YYYY.MM.N</c>.</summary>
    /// <param name="utcNow">The time, UTC.</param>
    /// <returns>The line.</returns>
    public Line LineAt(DateTime utcNow)
    {
        var values = this.parts[..^1].Select(part => part switch
        {
            Part.Year => utcNow.Year,
            Part.ShortYear => utcNow.Year - TwoDigitYearBase,
            Part.Month => utcNow.Month,
            Part.MonthDay => (utcNow.Month * 100) + utcNow.Day,
            _ => utcNow.Day,
        }).ToArray();
        return values.Length == 2 ? new Line(values[0], values[1], null) : new Line(values[0], values[1], values[2]);
    }

    /// <summary>Gets a value indicating whether a version's date parts are a real date and, for three parts, it has no revision.</summary>
    /// <param name="version">The version.</param>
    /// <returns><c>true</c> if it fits.</returns>
    public bool Fits(NuGetVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (this.PartCount == 3 && version.Revision != 0)
        {
            return false;
        }

        int[] numbers = [version.Major, version.Minor, version.Patch];
        int year = 0, month = 1, day = 1;
        for (var index = 0; index < this.parts.Length - 1; index++)
        {
            var number = numbers[index];
            switch (this.parts[index])
            {
                case Part.Year:
                    year = number;
                    break;
                case Part.ShortYear:
                    year = number + TwoDigitYearBase;
                    break;
                case Part.Month:
                    month = number;
                    break;
                case Part.MonthDay:
                    month = number / 100;
                    day = number % 100;
                    break;
                default:
                    day = number;
                    break;
            }
        }

        return year is >= 1 and <= 9999 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month);
    }

    /// <inheritdoc/>
    public bool Equals(CalendarPattern? other) => other is not null && this.parts.SequenceEqual(other.parts);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => this.Equals(obj as CalendarPattern);

    /// <inheritdoc/>
    public override int GetHashCode() => this.ToString().GetHashCode(StringComparison.Ordinal);

    /// <inheritdoc/>
    public override string ToString() => string.Join('.', this.parts.Select(part => part switch
    {
        Part.Year => "YYYY",
        Part.ShortYear => "YY",
        Part.Month => "MM",
        Part.MonthDay => "MMDD",
        Part.Day => "DD",
        _ => "N",
    }));
}
