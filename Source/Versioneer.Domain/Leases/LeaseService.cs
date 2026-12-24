// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LeaseService.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Leases;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Versioning;

/// <summary>
/// Serves a package's leases (ADR 0022): one build at a time holds the package's lease, finds its release base and
/// reserves its version in git (ADR 0024); the others wait in line, first come, first served. Every operation runs under the package lock, where
/// expiry and promotion are applied lazily (<see cref="LeaseLine"/>), so no background job is needed.
/// </summary>
public sealed class LeaseService
{
    private readonly ILeaseStore store;
    private readonly EcosystemRegistry ecosystems;
    private readonly LeaseSettings settings;

    /// <summary>Initializes a new instance of the <see cref="LeaseService"/> class.</summary>
    /// <param name="store">The lease store.</param>
    /// <param name="ecosystems">The ecosystems.</param>
    /// <param name="settings">The lease times; <see cref="LeaseSettings.Default"/> when <c>null</c>.</param>
    public LeaseService(ILeaseStore store, EcosystemRegistry ecosystems, LeaseSettings? settings = null)
    {
        this.store = store;
        this.ecosystems = ecosystems;
        this.settings = settings ?? LeaseSettings.Default;
    }

    /// <summary>
    /// Takes a lease: joins the package's waiting line, and holds the lease at once when nothing is ahead. The same run
    /// taking a lease again while its lease is live gets that lease back. A new lease deletes the package's old ended
    /// ones (<see cref="LeaseSettings.Retention"/>), so the database doesn't grow with every release.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The lease and its place in line.</returns>
    /// <exception cref="VersioningException">The request is invalid.</exception>
    public async Task<LeaseView> TakeAsync(TakeLeaseRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var key = PackageKey.Resolve(this.ecosystems, request.Ecosystem, request.Name);
        var commit = CommitSha.Normalize(request.Commit);
        var holdSeconds = this.settings.HoldSeconds(request.HoldSeconds);
        await using var session = await this.store.BeginAsync(cancellationToken).ConfigureAwait(false);
        var packageId = await session.LockPackageAsync(key, request.AccountId, request.Holder.Subject, cancellationToken).ConfigureAwait(false);
        var now = await session.GetUtcNowAsync(cancellationToken).ConfigureAwait(false);
        var queue = await LeaseLine.LoadAsync(session, packageId, now, this.settings, cancellationToken).ConfigureAwait(false);
        var lease = request.Holder.RunIdentity == null ? null : queue.Leases.FirstOrDefault(x => x.IsLive && x.IsOwnedBy(request.Holder));
        if (lease != null)
        {
            lease = queue.Renew(lease);
        }
        else
        {
            var fence = Math.Max(
                await session.GetLastLeaseFenceAsync(packageId, cancellationToken).ConfigureAwait(false),
                queue.Leases.Select(x => x.Fence).DefaultIfEmpty(0).Max()) + 1;
            lease = queue.Add(new LeaseRecord(
                Guid.CreateVersion7(),
                packageId,
                fence,
                LeaseState.Waiting,
                null,
                holdSeconds,
                now,
                null,
                now,
                now + this.settings.Expiry,
                null,
                null,
                request.Holder.Subject,
                request.Holder.Repository,
                request.Holder.RunIdentity,
                NullIfBlank(request.RunAttempt),
                request.Stage ?? string.Empty,
                commit));
            await session.DeleteEndedLeasesAsync(packageId, now - LeaseSettings.Retention, cancellationToken).ConfigureAwait(false);
        }

        await queue.SaveAsync(session, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new LeaseView(lease, queue.Position(lease));
    }

    /// <summary>Gets a lease and its place in line; the holder's poll keeps a live lease alive.</summary>
    /// <param name="ecosystem">The ecosystem.</param>
    /// <param name="name">The package name.</param>
    /// <param name="id">The lease's ID.</param>
    /// <param name="holder">The caller.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The lease, live or ended.</returns>
    /// <exception cref="VersioningException">The lease doesn't exist or is another run's.</exception>
    public Task<LeaseView> PollAsync(string ecosystem, string name, Guid id, LeaseHolder holder, CancellationToken cancellationToken) =>
        this.UseAsync(ecosystem, name, id, holder, false, (queue, lease) => lease.IsLive && lease.IsOwnedBy(holder) ? queue.Renew(lease) : lease, cancellationToken);

    /// <summary>Renews a live lease.</summary>
    /// <param name="ecosystem">The ecosystem.</param>
    /// <param name="name">The package name.</param>
    /// <param name="id">The lease's ID.</param>
    /// <param name="holder">The caller.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The lease.</returns>
    /// <exception cref="VersioningException">The lease doesn't exist, is another run's, or has ended or lapsed.</exception>
    public Task<LeaseView> RenewAsync(string ecosystem, string name, Guid id, LeaseHolder holder, CancellationToken cancellationToken) =>
        this.UseAsync(ecosystem, name, id, holder, true, (queue, lease) => queue.Renew(lease), cancellationToken);

    /// <summary>Releases a lease: leaves the waiting line, or ends the held lease so the next in line gets it. An ended or unknown lease is fine.</summary>
    /// <param name="ecosystem">The ecosystem.</param>
    /// <param name="name">The package name.</param>
    /// <param name="id">The lease's ID.</param>
    /// <param name="holder">The caller.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    /// <exception cref="VersioningException">The lease is another run's.</exception>
    public async Task ReleaseAsync(string ecosystem, string name, Guid id, LeaseHolder holder, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(holder);
        var key = PackageKey.Resolve(this.ecosystems, ecosystem, name);
        await using var session = await this.store.BeginAsync(cancellationToken).ConfigureAwait(false);
        if (await session.LockExistingPackageAsync(key, cancellationToken).ConfigureAwait(false) is not { } packageId)
        {
            return;
        }

        var now = await session.GetUtcNowAsync(cancellationToken).ConfigureAwait(false);
        var queue = await LeaseLine.LoadAsync(session, packageId, now, this.settings, cancellationToken).ConfigureAwait(false);
        if (queue.Find(id) is { IsLive: true } lease)
        {
            CheckOwner(lease, holder, key);
            queue.End(lease, LeaseEndReason.Released);
        }

        await queue.SaveAsync(session, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void CheckOwner(LeaseRecord lease, LeaseHolder holder, PackageKey key)
    {
        if (!holder.IsAdmin && !lease.IsOwnedBy(holder))
        {
            throw new VersioningException(VersioningError.LeaseOwnedByAnotherRun, $"The lease {lease.Id} of {key} belongs to another run.");
        }
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Loads the queue, finds the caller's lease, applies a change to it and saves. When <paramref name="needsLive"/>
    /// and the lease has ended or lapsed, the queue is saved anyway (so a lapse is recorded) before
    /// <see cref="VersioningError.LeaseEnded"/> is thrown.
    /// </summary>
    private async Task<LeaseView> UseAsync(
        string ecosystem,
        string name,
        Guid id,
        LeaseHolder holder,
        bool needsLive,
        Func<LeaseLine, LeaseRecord, LeaseRecord> change,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(holder);
        var key = PackageKey.Resolve(this.ecosystems, ecosystem, name);
        await using var session = await this.store.BeginAsync(cancellationToken).ConfigureAwait(false);
        var packageId = await session.LockExistingPackageAsync(key, cancellationToken).ConfigureAwait(false)
            ?? throw new VersioningException(VersioningError.LeaseNotFound, $"{key} has no lease {id}.");
        var now = await session.GetUtcNowAsync(cancellationToken).ConfigureAwait(false);
        var queue = await LeaseLine.LoadAsync(session, packageId, now, this.settings, cancellationToken).ConfigureAwait(false);
        var lease = queue.Find(id)
            ?? await session.FindLeaseAsync(packageId, id, cancellationToken).ConfigureAwait(false)
            ?? throw new VersioningException(VersioningError.LeaseNotFound, $"{key} has no lease {id}.");
        CheckOwner(lease, holder, key);
        if (!lease.IsLive && needsLive)
        {
            await queue.SaveAsync(session, cancellationToken).ConfigureAwait(false);
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            throw new VersioningException(VersioningError.LeaseEnded, $"The lease {id} of {key} has ended ({lease.EndReason?.ToString().ToLowerInvariant()}).");
        }

        var updated = change(queue, lease);
        await queue.SaveAsync(session, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new LeaseView(updated, queue.Find(id) is { } current ? queue.Position(current) : 0);
    }
}
