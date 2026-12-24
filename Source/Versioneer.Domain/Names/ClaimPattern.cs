// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ClaimPattern.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Names;

using System;
using System.Diagnostics.CodeAnalysis;
using Versioneer.Domain.Ecosystems;

/// <summary>
/// A name pattern in a claim, a trust policy or the protected-names list (plan §6.2): an exact name or a prefix
/// (<c>Sundew*</c>), in one ecosystem or in all (<c>*</c>). Written <c>nuget/Sundew*</c>; <c>*:Sundew*</c> and
/// <c>*/Sundew*</c> mean all ecosystems. Matched case-insensitively.
/// </summary>
public sealed record ClaimPattern
{
    /// <summary>The ecosystem value meaning "all ecosystems".</summary>
    public const string AllEcosystems = "*";

    /// <summary>The minimum number of characters before the <c>*</c> of a prefix.</summary>
    public const int MinimumPrefixLength = 4;

    private ClaimPattern(string ecosystem, string pattern, string normalizedPattern, bool isPrefix)
    {
        this.Ecosystem = ecosystem;
        this.Pattern = pattern;
        this.NormalizedPattern = normalizedPattern;
        this.IsPrefix = isPrefix;
    }

    /// <summary>Gets the ecosystem, or <see cref="AllEcosystems"/>.</summary>
    public string Ecosystem { get; }

    /// <summary>Gets the pattern as written, e.g. <c>Sundew*</c>.</summary>
    public string Pattern { get; }

    /// <summary>Gets the pattern in lower case, without the trailing <c>*</c>.</summary>
    public string NormalizedPattern { get; }

    /// <summary>Gets a value indicating whether the pattern is a prefix.</summary>
    public bool IsPrefix { get; }

    /// <summary>Parses <c>ecosystem/pattern</c> for a claim or trust policy, applying the claim rules.</summary>
    /// <param name="value">The value.</param>
    /// <param name="ecosystems">The known ecosystems, which validate exact names.</param>
    /// <param name="pattern">The pattern.</param>
    /// <param name="error">Why the value is rejected.</param>
    /// <returns><c>true</c> if valid.</returns>
    public static bool TryParse(string? value, EcosystemRegistry ecosystems, [NotNullWhen(true)] out ClaimPattern? pattern, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(ecosystems);
        pattern = null;
        if (!TrySplit(value, out var ecosystem, out var name))
        {
            error = $"'{value}' isn't a pattern. Write ecosystem/name or ecosystem/prefix*, e.g. nuget/Sundew*.";
            return false;
        }

        if (ecosystem != AllEcosystems)
        {
            if (!ecosystems.TryGet(ecosystem, out var known))
            {
                error = $"Unknown ecosystem '{ecosystem}'.";
                return false;
            }

            ecosystem = known.Name;
        }

        if (!TryCreate(ecosystem, name, out pattern, out error))
        {
            return false;
        }

        if (pattern.IsPrefix && pattern.NormalizedPattern.Length < MinimumPrefixLength)
        {
            error = $"A prefix needs at least {MinimumPrefixLength} characters before the '*' ('{name}').";
            pattern = null;
            return false;
        }

        if (!pattern.IsPrefix && ecosystem != AllEcosystems && ecosystems.TryGet(ecosystem, out var target) && !target.TryNormalizeName(name, out _))
        {
            error = $"'{name}' isn't a valid {ecosystem} package name.";
            pattern = null;
            return false;
        }

        return true;
    }

    /// <summary>Creates a pattern without the claim rules (minimum prefix length), e.g. for the protected-names list.</summary>
    /// <param name="ecosystem">The ecosystem, or <see cref="AllEcosystems"/>.</param>
    /// <param name="name">The name or prefix.</param>
    /// <param name="pattern">The pattern.</param>
    /// <param name="error">Why it is rejected.</param>
    /// <returns><c>true</c> if valid.</returns>
    public static bool TryCreate(string ecosystem, string? name, [NotNullWhen(true)] out ClaimPattern? pattern, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(ecosystem);
        pattern = null;
        if (string.IsNullOrWhiteSpace(name) || name.Trim() != name)
        {
            error = "The name pattern is empty or has surrounding spaces.";
            return false;
        }

        var star = name.IndexOf('*', StringComparison.Ordinal);
        if (star >= 0 && star != name.Length - 1)
        {
            error = $"'{name}' has a '*' that isn't at the end.";
            return false;
        }

        foreach (var character in name)
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character))
            {
                error = $"'{name}' contains spaces or control characters.";
                return false;
            }
        }

        var isPrefix = star >= 0;
        var stem = isPrefix ? name[..^1] : name;
        if (stem.Length == 0)
        {
            error = "A bare '*' would claim every name.";
            return false;
        }

        pattern = new ClaimPattern(ecosystem.ToLowerInvariant(), name, stem.ToLowerInvariant(), isPrefix);
        error = null;
        return true;
    }

    /// <summary>Gets a value indicating whether the pattern matches a package.</summary>
    /// <param name="ecosystem">The package's ecosystem.</param>
    /// <param name="name">The package name.</param>
    /// <returns><c>true</c> if it matches.</returns>
    public bool Matches(string ecosystem, string name)
    {
        ArgumentNullException.ThrowIfNull(ecosystem);
        ArgumentNullException.ThrowIfNull(name);
        if (this.Ecosystem != AllEcosystems && !this.Ecosystem.Equals(ecosystem, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var lower = name.ToLowerInvariant();
        return this.IsPrefix ? lower.StartsWith(this.NormalizedPattern, StringComparison.Ordinal) : lower == this.NormalizedPattern;
    }

    /// <summary>Gets a value indicating whether some package name would match both patterns.</summary>
    /// <param name="other">The other pattern.</param>
    /// <returns><c>true</c> if they overlap.</returns>
    public bool Overlaps(ClaimPattern other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (this.Ecosystem != AllEcosystems && other.Ecosystem != AllEcosystems && this.Ecosystem != other.Ecosystem)
        {
            return false;
        }

        return (this.IsPrefix, other.IsPrefix) switch
        {
            (false, false) => this.NormalizedPattern == other.NormalizedPattern,
            (true, false) => other.NormalizedPattern.StartsWith(this.NormalizedPattern, StringComparison.Ordinal),
            (false, true) => this.NormalizedPattern.StartsWith(other.NormalizedPattern, StringComparison.Ordinal),
            _ => this.NormalizedPattern.StartsWith(other.NormalizedPattern, StringComparison.Ordinal)
                 || other.NormalizedPattern.StartsWith(this.NormalizedPattern, StringComparison.Ordinal),
        };
    }

    /// <summary>Gets a value indicating whether every name the other pattern matches is matched by this one.</summary>
    /// <param name="other">The other pattern.</param>
    /// <returns><c>true</c> if this pattern covers it.</returns>
    public bool Covers(ClaimPattern other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (this.Ecosystem != AllEcosystems && this.Ecosystem != other.Ecosystem)
        {
            return false;
        }

        return this.IsPrefix
            ? other.NormalizedPattern.StartsWith(this.NormalizedPattern, StringComparison.Ordinal)
            : !other.IsPrefix && other.NormalizedPattern == this.NormalizedPattern;
    }

    /// <inheritdoc/>
    public override string ToString() => $"{this.Ecosystem}/{this.Pattern}";

    /// <inheritdoc/>
    public bool Equals(ClaimPattern? other) =>
        other is not null && this.Ecosystem == other.Ecosystem && this.NormalizedPattern == other.NormalizedPattern && this.IsPrefix == other.IsPrefix;

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(this.Ecosystem, this.NormalizedPattern, this.IsPrefix);

    private static bool TrySplit(string? value, [NotNullWhen(true)] out string? ecosystem, [NotNullWhen(true)] out string? name)
    {
        ecosystem = null;
        name = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var separator = value.StartsWith("*:", StringComparison.Ordinal) ? 1 : value.IndexOf('/', StringComparison.Ordinal);
        if (separator <= 0 || separator == value.Length - 1)
        {
            return false;
        }

        ecosystem = value[..separator].ToLowerInvariant();
        name = value[(separator + 1)..];
        return true;
    }
}
