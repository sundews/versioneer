// --------------------------------------------------------------------------------------------------------------------
// <copyright file="InMemoryLeaseStore.cs" company="Sundews">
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
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Leases;

/// <summary>
/// An <see cref="ILeaseStore"/> in memory, with a settable clock. Sessions are serialized by one lock and their writes
/// are applied on commit, like a transaction.
/// </summary>
public sealed class InMemoryLeaseStore : ILeaseStore, IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<(string Ecosystem, string Name), StoredPackage> packages = [];
    private long nextId = 1;

    public DateTime UtcNow { get; set; } = DateTime.UtcNow;

    /// <summary>Gets the package's leases, live and ended, in fence order (ADR 0022).</summary>
    public IReadOnlyList<LeaseRecord> GetLeases(PackageKey key) =>
        this.packages.TryGetValue((key.Ecosystem, key.NormalizedName), out var package) ? [.. package.Leases.OrderBy(x => x.Fence)] : [];

    public async Task<ILeaseStoreSession> BeginAsync(CancellationToken cancellationToken)
    {
        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Session(this);
    }

    public void Dispose() => this.gate.Dispose();

    private StoredPackage Get(long id) => this.packages.Values.Single(x => x.Id == id);

    private sealed class StoredPackage(long id)
    {
        public long Id { get; } = id;

        public List<LeaseRecord> Leases { get; } = [];
    }

    private sealed class Session(InMemoryLeaseStore store) : ILeaseStoreSession
    {
        private readonly List<Action> pending = [];
        private bool disposed;

        public Task<long> LockPackageAsync(PackageKey key, long? accountId, string actor, CancellationToken cancellationToken)
        {
            if (!store.packages.TryGetValue((key.Ecosystem, key.NormalizedName), out var package))
            {
                package = new StoredPackage(store.nextId++);
                store.packages.Add((key.Ecosystem, key.NormalizedName), package);
            }

            return Task.FromResult(package.Id);
        }

        public Task<long?> LockExistingPackageAsync(PackageKey key, CancellationToken cancellationToken) =>
            Task.FromResult(store.packages.TryGetValue((key.Ecosystem, key.NormalizedName), out var package) ? package.Id : (long?)null);

        public Task<DateTime> GetUtcNowAsync(CancellationToken cancellationToken) => Task.FromResult(store.UtcNow);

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

        public Task DeleteEndedLeasesAsync(long packageId, DateTime endedBefore, CancellationToken cancellationToken)
        {
            var leases = store.Get(packageId).Leases;
            this.pending.Add(() => leases.RemoveAll(x => x.State == LeaseState.Ended && x.EndedAt < endedBefore && x.Fence < leases.Max(y => y.Fence)));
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
