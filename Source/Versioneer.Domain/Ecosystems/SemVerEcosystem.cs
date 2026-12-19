// --------------------------------------------------------------------------------------------------------------------
// <copyright file="SemVerEcosystem.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Ecosystems;

using System.Diagnostics.CodeAnalysis;
using NuGet.Versioning;
using Versioneer.Domain.Versioning;

/// <summary>
/// A generic ecosystem for anything versioned with strict SemVer 2.0: case-sensitive names, exactly three version
/// numbers, so only three-part schemes are available.
/// </summary>
public sealed class SemVerEcosystem : IEcosystem
{
    /// <summary>The longest name accepted (npm's limit).</summary>
    public const int MaxNameLength = 214;

    /// <inheritdoc/>
    public string Name => "semver";

    /// <inheritdoc/>
    public bool TryNormalizeName(string name, [NotNullWhen(true)] out string? normalizedName)
    {
        normalizedName = null;
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
        {
            return false;
        }

        foreach (var character in name)
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character))
            {
                return false;
            }
        }

        normalizedName = name;
        return true;
    }

    /// <inheritdoc/>
    public bool SupportsScheme(VersioningScheme scheme) => scheme?.PartCount == 3;

    /// <inheritdoc/>
    public bool IsValidVersion(string fullVersion) => SemanticVersion.TryParse(fullVersion, out _);
}
