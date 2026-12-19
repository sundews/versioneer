// --------------------------------------------------------------------------------------------------------------------
// <copyright file="CommitSha.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Allocation;

using System.Diagnostics.CodeAnalysis;
using Versioneer.Domain.Versioning;

/// <summary>
/// The commit a version was built from (ADR 0021): a full git object name, 40 hex digits for SHA-1 or 64 for SHA-256,
/// stored in lower case. Abbreviated names aren't accepted: they can become ambiguous as a repository grows.
/// </summary>
public static class CommitSha
{
    /// <summary>Normalizes a commit to lower case, if it is one.</summary>
    /// <param name="value">The value.</param>
    /// <param name="commit">The commit in lower case.</param>
    /// <returns><c>true</c> if the value is a full commit name.</returns>
    public static bool TryNormalize([NotNullWhen(true)] string? value, [NotNullWhen(true)] out string? commit)
    {
        commit = null;
        if (value is not { Length: 40 or 64 })
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!char.IsAsciiHexDigit(character))
            {
                return false;
            }
        }

        commit = value.ToLowerInvariant();
        return true;
    }

    /// <summary>Normalizes a commit sent by a client; empty means none.</summary>
    /// <param name="value">The value, or <c>null</c>.</param>
    /// <returns>The commit in lower case, or <c>null</c>.</returns>
    /// <exception cref="VersioningException">The value isn't a full commit name.</exception>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        return TryNormalize(value, out var commit)
            ? commit
            : throw new VersioningException(VersioningError.InvalidRequest, $"'commit' must be a full commit name, 40 or 64 hex digits; '{value}' isn't.");
    }
}
