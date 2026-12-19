// --------------------------------------------------------------------------------------------------------------------
// <copyright file="IBumpVectorHarness.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.Testing;

using System;
using System.Threading.Tasks;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Versioning;

/// <summary>Lets <see cref="BumpVectorRunner"/> run against different stores.</summary>
public interface IBumpVectorHarness
{
    /// <summary>Gets a value indicating whether the store's clock can be set. Without it, cases that set the time are skipped and prerelease timestamps aren't compared.</summary>
    bool HasClock { get; }

    /// <summary>Creates a store holding the package in the given state.</summary>
    Task<IVersionStore> CreateStoreAsync(PackageKey key, BumpVectorState state, DateTime now);

    /// <summary>Records the allocations in the line as seen on the expected feed.</summary>
    Task MarkSeenAsync(PackageKey key, Line line);

    /// <summary>Sets the store's clock, if <see cref="HasClock"/>.</summary>
    void SetUtcNow(DateTime now);
}
