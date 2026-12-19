// --------------------------------------------------------------------------------------------------------------------
// <copyright file="InMemoryVersionStore.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.Testing;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Leases;
using Versioneer.Domain.Versioning;

/// <summary>
/// An <see cref="IVersionStore"/> in memory, with a settable clock. Sessions are serialized by one lock and their writes
/// are applied on commit, like a transaction.
/// </summary>
public sealed class InMemoryVersionStore : IVersionStore, IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<(string Ecosystem, string Name), StoredPackage> packages = [];
    private long nextId = 1;
    private long nextAllocationId = 1;

    public DateTime UtcNow { get; set; } = DateTime.UtcNow;

    public void SeedPackage(PackageKey key, VersioningScheme? scheme, Line? currentLine, bool hasExpectedFeed, int patchStep = PatchSteps.Default)
    {
        var package = this.GetOrCreate(key);
        package.Scheme = scheme;
        package.CurrentLine = currentLine;
        package.HasExpectedFeed = hasExpectedFeed;
        package.PatchStep = patchStep;
    }

    /// <summary>Sets the package's patch step (ADR 0023), as the package settings do.</summary>
    public void SetPatchStep(PackageKey key, int patchStep) => this.GetOrCreate(key).PatchStep = patchStep;

    public void SeedAllocation(PackageKey key, NuGetVersion version, VersioningScheme scheme, string? commit = null)
    {
        var package = this.GetOrCreate(key);
        package.Allocations.Add(new AllocationRecord(package.Id, scheme.LineOf(version), version, "seed", Bump.None, null, null, DateTime.MinValue, commit, this.nextAllocationId++));
    }

    public void SeedObservation(PackageKey key, NuGetVersion version) =>
        this.GetOrCreate(key).Observations.Add(version);

    /// <summary>Records every allocation in the line as seen on the expected feed.</summary>
    public void MarkSeen(PackageKey key, Line line)
    {
        var package = this.GetOrCreate(key);
        package.Observations.AddRange(package.Allocations.Where(x => line.Contains(x.Version)).Select(x => x.Version));
    }

    public IReadOnlyList<AllocationRecord> GetAllocations(PackageKey key) => [.. this.GetOrCreate(key).Allocations];

    /// <summary>Gets the package's leases, live and ended, in fence order (ADR 0022).</summary>
    public IReadOnlyList<LeaseRecord> GetLeases(PackageKey key) => [.. this.GetOrCreate(key).Leases.OrderBy(x => x.Fence)];

    public async Task<IVersionStoreSession> BeginAsync(CancellationToken cancellationToken)
    {
        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Session(this);
    }

    public void Dispose() => this.gate.Dispose();

    private StoredPackage GetOrCreate(PackageKey key)
    {
        if (!this.packages.TryGetValue((key.Ecosystem, key.NormalizedName), out var package))
        {
            package = new StoredPackage(this.nextId++);
            this.packages.Add((key.Ecosystem, key.NormalizedName), package);
        }

        return package;
    }

    private StoredPackage Get(long id) => this.packages.Values.Single(x => x.Id == id);

    private sealed class StoredPackage(long id)
    {
        public long Id { get; } = id;

        public VersioningScheme? Scheme { get; set; }

        public Line? CurrentLine { get; set; }

        public LastBump? LastBump { get; set; }

        public DateTime? LastPrereleaseAt { get; set; }

        public bool HasExpectedFeed { get; set; }

        public int StableAllocationsPerHour { get; set; } = 60;

        public int PatchStep { get; set; } = PatchSteps.Default;

        public List<AllocationRecord> Allocations { get; } = [];

        public List<LeaseRecord> Leases { get; } = [];

        public List<NuGetVersion> Observations { get; } = [];
    }

    private sealed class Session(InMemoryVersionStore store) : IVersionStoreSession
    {
        private readonly List<Action> pending = [];
        private bool disposed;

        public Task<PackageRecord> LockPackageAsync(PackageKey key, long? accountId, CancellationToken cancellationToken)
        {
            var package = store.GetOrCreate(key);
            return Task.FromResult(new PackageRecord(package.Id, package.Scheme, package.CurrentLine, package.LastBump, package.LastPrereleaseAt, package.StableAllocationsPerHour, package.HasExpectedFeed, package.PatchStep));
        }

        public Task<PackageRecord?> LockExistingPackageAsync(PackageKey key, CancellationToken cancellationToken)
        {
            if (!store.packages.TryGetValue((key.Ecosystem, key.NormalizedName), out var package))
            {
                return Task.FromResult<PackageRecord?>(null);
            }

            return Task.FromResult<PackageRecord?>(new PackageRecord(package.Id, package.Scheme, package.CurrentLine, package.LastBump, package.LastPrereleaseAt, package.StableAllocationsPerHour, package.HasExpectedFeed, package.PatchStep));
        }

        public Task SetSchemeAsync(long packageId, VersioningScheme scheme, CancellationToken cancellationToken)
        {
            var package = store.Get(packageId);
            this.pending.Add(() => package.Scheme = scheme);
            return Task.CompletedTask;
        }

        public Task<bool> VersionExistsAsync(long packageId, NuGetVersion version, CancellationToken cancellationToken)
        {
            var package = store.Get(packageId);
            return Task.FromResult(package.Allocations.Select(x => x.Version).Concat(package.Observations).Any(x => VersionComparer.Version.Equals(x, version)));
        }

        public Task<DateTime> GetUtcNowAsync(CancellationToken cancellationToken) => Task.FromResult(store.UtcNow);

        public Task<AllocationRecord?> FindAllocationByRunAsync(long packageId, string runIdentity, CancellationToken cancellationToken) =>
            Task.FromResult(store.Get(packageId).Allocations.FirstOrDefault(x => x.RunIdentity == runIdentity));

        public Task<IReadOnlyCollection<NuGetVersion>> GetKnownVersionsAsync(long packageId, int major, int minor, CancellationToken cancellationToken)
        {
            var package = store.Get(packageId);
            IReadOnlyCollection<NuGetVersion> versions = package.Allocations.Select(x => x.Version)
                .Concat(package.Observations)
                .Where(x => x.Major == major && x.Minor == minor)
                .ToList();
            return Task.FromResult(versions);
        }

        public Task<bool> IsStableVersionSeenAsync(long packageId, Line line, CancellationToken cancellationToken) =>
            Task.FromResult(store.Get(packageId).Observations.Any(x => !x.IsPrerelease && line.Contains(x)));

        public Task<bool> IsAnyStableVersionSeenAsync(long packageId, CancellationToken cancellationToken) =>
            Task.FromResult(store.Get(packageId).Observations.Any(x => !x.IsPrerelease));

        public Task<int> CountStableAllocationsAsync(long packageId, Line line, DateTime since, CancellationToken cancellationToken) =>
            Task.FromResult(store.Get(packageId).Allocations.Count(x => x.Line == line && x.CreatedAt >= since));

        public Task<bool> HasStableAllocationAsync(long packageId, CancellationToken cancellationToken) =>
            Task.FromResult(store.Get(packageId).Allocations.Count > 0);

        public Task<IReadOnlyCollection<NuGetVersion>> GetAllocatedVersionsAsync(long packageId, int major, int minor, CancellationToken cancellationToken)
        {
            IReadOnlyCollection<NuGetVersion> versions = store.Get(packageId).Allocations.Select(x => x.Version).Where(x => x.Major == major && x.Minor == minor).ToList();
            return Task.FromResult(versions);
        }

        public Task<long> AddAllocationAsync(AllocationRecord allocation, CancellationToken cancellationToken)
        {
            var package = store.Get(allocation.PackageId);
            if (package.Allocations.Any(x => VersionComparer.Default.Equals(x.Version, allocation.Version)))
            {
                throw new InvalidOperationException($"{allocation.Version} is already allocated.");
            }

            var id = store.nextAllocationId++;
            this.pending.Add(() => package.Allocations.Add(allocation with { Id = id }));
            return Task.FromResult(id);
        }

        public Task UpdatePackageAsync(long packageId, Line? currentLine, LastBump? lastBump, DateTime? lastPrereleaseAt, CancellationToken cancellationToken)
        {
            var package = store.Get(packageId);
            this.pending.Add(() =>
            {
                package.CurrentLine = currentLine;
                package.LastBump = lastBump;
                package.LastPrereleaseAt = lastPrereleaseAt;
            });
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<LeaseRecord>> GetLiveLeasesAsync(long packageId, CancellationToken cancellationToken)
        {
            IReadOnlyList<LeaseRecord> leases = store.Get(packageId).Leases.Where(x => x.IsLive).OrderBy(x => x.Fence).ToList();
            return Task.FromResult(leases);
        }

        public Task<LeaseRecord?> FindLeaseAsync(long packageId, Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(store.Get(packageId).Leases.FirstOrDefault(x => x.Id == id));

        public Task<long> GetLastLeaseFenceAsync(long packageId, CancellationToken cancellationToken) =>
            Task.FromResult(store.Get(packageId).Leases.Select(x => x.Fence).DefaultIfEmpty(0).Max());

        public Task AddLeaseAsync(LeaseRecord lease, CancellationToken cancellationToken)
        {
            var package = store.Get(lease.PackageId);
            this.pending.Add(() => package.Leases.Add(lease));
            return Task.CompletedTask;
        }

        public Task UpdateLeaseAsync(LeaseRecord lease, CancellationToken cancellationToken)
        {
            var package = store.Get(lease.PackageId);
            this.pending.Add(() => package.Leases[package.Leases.FindIndex(x => x.Id == lease.Id)] = lease);
            return Task.CompletedTask;
        }

        public Task CommitAsync(CancellationToken cancellationToken)
        {
            foreach (var action in this.pending)
            {
                action();
            }

            this.pending.Clear();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            if (!this.disposed)
            {
                this.disposed = true;
                store.gate.Release();
            }

            return ValueTask.CompletedTask;
        }
    }
}
