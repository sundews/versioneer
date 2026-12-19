// --------------------------------------------------------------------------------------------------------------------
// <copyright file="IEcosystem.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Ecosystems;

using System.Diagnostics.CodeAnalysis;
using Versioneer.Domain.Versioning;

/// <summary>A package ecosystem (plan §5.2): its name rules and version rules. Feed watchers and manifest writers come later.</summary>
public interface IEcosystem
{
    /// <summary>Gets the ecosystem's name, the first part of a package ID (<c>nuget/Sundew.Base</c>).</summary>
    string Name { get; }

    /// <summary>Validates and normalizes a package name, so that names that mean the same package compare equal.</summary>
    /// <param name="name">The name.</param>
    /// <param name="normalizedName">The normalized name.</param>
    /// <returns><c>true</c> if the name is valid.</returns>
    bool TryNormalizeName(string name, [NotNullWhen(true)] out string? normalizedName);

    /// <summary>Gets a value indicating whether the ecosystem supports the scheme (ADR 0010), checked when the scheme is set.</summary>
    /// <param name="scheme">The scheme.</param>
    /// <returns><c>true</c> if supported.</returns>
    bool SupportsScheme(VersioningScheme scheme);

    /// <summary>Gets a value indicating whether a full version string is valid in the ecosystem.</summary>
    /// <param name="fullVersion">The version, including any prerelease label and metadata.</param>
    /// <returns><c>true</c> if valid.</returns>
    bool IsValidVersion(string fullVersion);
}
