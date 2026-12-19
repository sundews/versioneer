// --------------------------------------------------------------------------------------------------------------------
// <copyright file="EcosystemRegistry.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Ecosystems;

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

/// <summary>The ecosystems Versioneer knows.</summary>
public sealed class EcosystemRegistry
{
    private readonly Dictionary<string, IEcosystem> ecosystems;

    /// <summary>Initializes a new instance of the <see cref="EcosystemRegistry"/> class.</summary>
    /// <param name="ecosystems">The ecosystems.</param>
    public EcosystemRegistry(IEnumerable<IEcosystem> ecosystems)
    {
        ArgumentNullException.ThrowIfNull(ecosystems);
        this.ecosystems = new Dictionary<string, IEcosystem>(StringComparer.OrdinalIgnoreCase);
        foreach (var ecosystem in ecosystems)
        {
            this.ecosystems.Add(ecosystem.Name, ecosystem);
        }
    }

    /// <summary>Gets the ecosystems available in v1: <c>nuget</c> and <c>semver</c>.</summary>
    public static EcosystemRegistry Default { get; } = new([new NuGetEcosystem(), new SemVerEcosystem()]);

    /// <summary>Gets an ecosystem by name, ignoring case.</summary>
    /// <param name="name">The name.</param>
    /// <param name="ecosystem">The ecosystem.</param>
    /// <returns><c>true</c> if found.</returns>
    public bool TryGet(string name, [NotNullWhen(true)] out IEcosystem? ecosystem) =>
        this.ecosystems.TryGetValue(name, out ecosystem);
}
