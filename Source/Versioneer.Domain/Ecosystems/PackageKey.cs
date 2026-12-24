// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PackageKey.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Ecosystems;

using System;
using Versioneer.Domain.Versioning;

/// <summary>Identifies a package.</summary>
/// <param name="Ecosystem">The ecosystem name, e.g. <c>nuget</c>.</param>
/// <param name="Name">The name as first sent by a client.</param>
/// <param name="NormalizedName">The name normalized by the ecosystem; unique within the ecosystem.</param>
public sealed record PackageKey(string Ecosystem, string Name, string NormalizedName)
{
    /// <inheritdoc/>
    public override string ToString() => $"{this.Ecosystem}/{this.Name}";

    /// <summary>Resolves a package from the names a client sent.</summary>
    /// <param name="ecosystems">The known ecosystems.</param>
    /// <param name="ecosystemName">The ecosystem name.</param>
    /// <param name="name">The package name.</param>
    /// <returns>The key.</returns>
    /// <exception cref="VersioningException">
    /// The ecosystem is unknown (<see cref="VersioningError.UnknownEcosystem"/>) or the name isn't valid in it
    /// (<see cref="VersioningError.InvalidPackageName"/>).
    /// </exception>
    internal static PackageKey Resolve(EcosystemRegistry ecosystems, string ecosystemName, string name)
    {
        ArgumentNullException.ThrowIfNull(ecosystems);
        if (!ecosystems.TryGet(ecosystemName, out var ecosystem))
        {
            throw new VersioningException(VersioningError.UnknownEcosystem, $"Unknown ecosystem '{ecosystemName}'.");
        }

        if (!ecosystem.TryNormalizeName(name, out var normalizedName))
        {
            throw new VersioningException(VersioningError.InvalidPackageName, $"'{name}' isn't a valid {ecosystem.Name} package name.");
        }

        return new PackageKey(ecosystem.Name, name, normalizedName);
    }
}
