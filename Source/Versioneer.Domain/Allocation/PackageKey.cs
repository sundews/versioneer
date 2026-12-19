// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PackageKey.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Allocation;

/// <summary>Identifies a package.</summary>
/// <param name="Ecosystem">The ecosystem name, e.g. <c>nuget</c>.</param>
/// <param name="Name">The name as first sent by a client.</param>
/// <param name="NormalizedName">The name normalized by the ecosystem; unique within the ecosystem.</param>
public sealed record PackageKey(string Ecosystem, string Name, string NormalizedName)
{
    /// <inheritdoc/>
    public override string ToString() => $"{this.Ecosystem}/{this.Name}";
}
