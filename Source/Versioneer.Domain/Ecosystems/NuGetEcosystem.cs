// --------------------------------------------------------------------------------------------------------------------
// <copyright file="NuGetEcosystem.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Ecosystems;

using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using NuGet.Versioning;
using Versioneer.Domain.Versioning;

/// <summary>NuGet: case-insensitive IDs, NuGet versions with an optional fourth (revision) number.</summary>
public sealed partial class NuGetEcosystem : IEcosystem
{
    /// <summary>The longest package ID nuget.org accepts.</summary>
    public const int MaxIdLength = 100;

    /// <inheritdoc/>
    public string Name => "nuget";

    /// <inheritdoc/>
    public bool TryNormalizeName(string name, [NotNullWhen(true)] out string? normalizedName)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxIdLength || !PackageId().IsMatch(name))
        {
            normalizedName = null;
            return false;
        }

        normalizedName = name.ToLowerInvariant();
        return true;
    }

    /// <inheritdoc/>
    public bool SupportsScheme(VersioningScheme scheme) => true;

    /// <inheritdoc/>
    public bool IsValidVersion(string fullVersion) => NuGetVersion.TryParse(fullVersion, out _);

    // The same rule as NuGet's PackageIdValidator.
    [GeneratedRegex(@"^\w+([.-]\w+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageId();
}
