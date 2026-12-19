// --------------------------------------------------------------------------------------------------------------------
// <copyright file="InMemoryBumpVectorHarness.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.Testing;

using System;
using System.Threading.Tasks;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Versioning;

/// <summary>Runs bump vectors against <see cref="InMemoryVersionStore"/>.</summary>
public sealed class InMemoryBumpVectorHarness : IBumpVectorHarness, IDisposable
{
    private InMemoryVersionStore? store;

    public bool HasClock => true;

    public void Dispose() => this.store?.Dispose();

    public Task<IVersionStore> CreateStoreAsync(PackageKey key, BumpVectorState state, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(state);
        this.store?.Dispose();
        this.store = new InMemoryVersionStore { UtcNow = now };
        this.store.SeedPackage(key, state.Scheme, state.Line, state.HasExpectedFeed, state.PatchStep);
        foreach (var version in state.Known)
        {
            this.store.SeedAllocation(key, version, state.Scheme ?? VersioningScheme.ThreePart);
        }

        if (state.HasExpectedFeed)
        {
            this.store.SeedObservation(key, BumpVectorRunner.SeenBeforeVersion);
        }

        if (state.SeenInLine && state.Line.HasValue)
        {
            this.store.MarkSeen(key, state.Line.Value);
        }

        return Task.FromResult<IVersionStore>(this.store);
    }

    public Task MarkSeenAsync(PackageKey key, Line line)
    {
        this.store!.MarkSeen(key, line);
        return Task.CompletedTask;
    }

    public void SetUtcNow(DateTime now) => this.store!.UtcNow = now;
}
