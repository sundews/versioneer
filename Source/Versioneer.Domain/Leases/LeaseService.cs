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
using NuGet.Versioning;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Versioning;

/// <summary>
/// Serves a package's leases (ADR 0022): one build at a time holds the package's lease, finds its release base and
/// allocates; the others wait in line, first come, first served. Every operation runs under the package lock, where
/// expiry and promotion are applied lazily (<see cref="LeaseLine"/>), so no background job is needed.
/// </summary>
public sealed class LeaseService
{
    private readonly IVersionStore store;
    private readonly EcosystemRegistry ecosystems;
    private readonly LeaseSettings settings;

    /// <summary>Initializes a new instance of the <see cref="LeaseService"/> class.</summary>
    /// <param name="store">The version store.</param>
    /// <param name="ecosystems">The ecosystems.</param>
    /// <param name="settings">The lease times; <see cref="LeaseSettings.Default"/> when <c>null</c>.</param>
    public LeaseService(IVersionStore store, EcosystemRegistry ecosystems, LeaseSettings? settings = null)
    {
        this.store = store;
        this.ecosystems = ecosystems;
        this.settings = settings ?? LeaseSettings.Default;
    }

    /// <summary>
    /// Takes a lease: joins the package's waiting line, and holds the lease at once when nothing is ahead. The same run
    /// taking a lease again while its lease is live gets that lease back.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The lease and its place in line.</returns>
    /// <exception cref="VersioningException">The request is invalid.</exception>
    public async Task<LeaseView> TakeAsync(TakeLeaseRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (_, key) = NextVersionService.Resolve(this.ecosystems, request.Ecosystem, request.Name);
        var commit = CommitSha.Normalize(request.Commit);
        var holdSeconds = this.settings.HoldSeconds(request.HoldSeconds);
        await using var session = await this.store.BeginAsync(cancellationToken).ConfigureAwait(false);
        var package = await session.LockPackageAsync(key, request.AccountId, cancellationToken).ConfigureAwait(false);
        var now = await session.GetUtcNowAsync(cancellationToken).ConfigureAwait(false);
        var queue = await LeaseLine.LoadAsync(session, package.Id, now, this.settings, cancellationToken).ConfigureAwait(false);
        var lease = request.Holder.RunIdentity == null ? null : queue.Leases.FirstOrDefault(x => x.IsLive && x.IsOwnedBy(request.Holder));
        if (lease != null)
        {
            lease = queue.Renew(lease);
        }
        else
        {
            var fence = Math.Max(
                await session.GetLastLeaseFenceAsync(package.Id, cancellationToken).ConfigureAwait(false),
                queue.Leases.Select(x => x.Fence).DefaultIfEmpty(0).Max()) + 1;
            lease = queue.Add(new LeaseRecord(
                Guid.CreateVersion7(),
                package.Id,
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
                commit,
                false,
                null,
                null,
                null));
        }

        await queue.SaveAsync(session, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new LeaseView(lease, queue.Position(lease), PatchSteps.For(package.Scheme, package.PatchStep));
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
        this.UseAsync(ecosystem, name, id, holder, false, (queue, lease, _) => lease.IsLive && lease.IsOwnedBy(holder) ? queue.Renew(lease) : lease, cancellationToken);

    /// <summary>Renews a live lease.</summary>
    /// <param name="ecosystem">The ecosystem.</param>
    /// <param name="name">The package name.</param>
    /// <param name="id">The lease's ID.</param>
    /// <param name="holder">The caller.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The lease.</returns>
    /// <exception cref="VersioningException">The lease doesn't exist, is another run's, or has ended or lapsed.</exception>
    public Task<LeaseView> RenewAsync(string ecosystem, string name, Guid id, LeaseHolder holder, CancellationToken cancellationToken) =>
        this.UseAsync(ecosystem, name, id, holder, true, (queue, lease, _) => queue.Renew(lease), cancellationToken);

    /// <summary>Stores the release base on the caller's held lease, not as a hotfix.</summary>
    /// <param name="ecosystem">The ecosystem.</param>
    /// <param name="name">The package name.</param>
    /// <param name="id">The lease's ID.</param>
    /// <param name="holder">The caller.</param>
    /// <param name="baseVersion">The base version, or <c>null</c>.</param>
    /// <param name="baseCommit">The base's commit, or <c>null</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The lease.</returns>
    /// <exception cref="VersioningException">The lease isn't held, the base was set to other values, or the base is invalid.</exception>
    public Task<LeaseView> SetBaseAsync(string ecosystem, string name, Guid id, LeaseHolder holder, string? baseVersion, string? baseCommit, CancellationToken cancellationToken) =>
        this.SetBaseAsync(ecosystem, name, id, holder, baseVersion, baseCommit, false, cancellationToken);

    /// <summary>
    /// Stores the release base on the caller's held lease: the highest stable version on the build's history and its
    /// commit, or none before the first release, and whether the build is a hotfix of it (ADR 0023). Setting the same
    /// base again changes nothing.
    /// </summary>
    /// <param name="ecosystem">The ecosystem.</param>
    /// <param name="name">The package name.</param>
    /// <param name="id">The lease's ID.</param>
    /// <param name="holder">The caller.</param>
    /// <param name="baseVersion">The base version, or <c>null</c>.</param>
    /// <param name="baseCommit">The base's commit, or <c>null</c>.</param>
    /// <param name="hotfix">
    /// Whether the build is a hotfix of the base (ADR 0023): its client found a release in the base's line at or above
    /// the boundary after the base that isn't on the build's history, and the build isn't on that release's history.
    /// Refused without a base and when the package's patch step is 1, which leaves no room.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The lease.</returns>
    /// <exception cref="VersioningException">The lease isn't held, the base was set to other values, the base is invalid, or there is no room for a hotfix.</exception>
    public Task<LeaseView> SetBaseAsync(string ecosystem, string name, Guid id, LeaseHolder holder, string? baseVersion, string? baseCommit, bool hotfix, CancellationToken cancellationToken)
    {
        string? version = null;
        if (!string.IsNullOrWhiteSpace(baseVersion))
        {
            if (!NuGetVersion.TryParse(baseVersion, out var parsed) || parsed.IsPrerelease)
            {
                throw new VersioningException(VersioningError.InvalidRequest, $"'baseVersion' must be a stable version; '{baseVersion}' isn't.");
            }

            version = parsed.ToNormalizedString();
        }

        var commit = CommitSha.Normalize(baseCommit);
        if (version == null && commit != null)
        {
            throw new VersioningException(VersioningError.InvalidRequest, "'baseCommit' needs 'baseVersion'.");
        }

        if (hotfix && version == null)
        {
            throw new VersioningException(VersioningError.HotfixNotAllowed, "A hotfix needs a release base: 'hotfix' needs 'baseVersion'.");
        }

        return this.UseAsync(
            ecosystem,
            name,
            id,
            holder,
            true,
            (queue, lease, package) =>
            {
                if (lease.State == LeaseState.Waiting)
                {
                    throw new VersioningException(VersioningError.LeaseNotHeld, $"The lease {id} is still waiting; the release base is set once it is held.");
                }

                if (lease.BaseSet)
                {
                    return lease.BaseVersion == version && lease.BaseCommit == commit && lease.Hotfix == hotfix
                        ? queue.Renew(lease)
                        : throw new VersioningException(
                            VersioningError.LeaseBaseConflict,
                            $"The lease {id} has the release base {Describe(lease.BaseVersion, lease.BaseCommit, lease.Hotfix)} already; it isn't changed to {Describe(version, commit, hotfix)}.");
                }

                if (hotfix && PatchSteps.For(package.Scheme, package.PatchStep) == PatchSteps.Default)
                {
                    throw new VersioningException(
                        VersioningError.HotfixNotAllowed,
                        $"{package.Scheme?.Name ?? VersioningScheme.ThreePartName} packages with patch step 1 leave no room for hotfixes: every patch is an ordinary release. Release an ordinary patch (vnr prepare without --hotfix true), or set the package's patch step to 10 or 100 (three-part only).");
                }

                return queue.SetBase(lease, version, commit, hotfix);
            },
            cancellationToken);
    }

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
        var (_, key) = NextVersionService.Resolve(this.ecosystems, ecosystem, name);
        await using var session = await this.store.BeginAsync(cancellationToken).ConfigureAwait(false);
        var package = await session.LockExistingPackageAsync(key, cancellationToken).ConfigureAwait(false);
        if (package == null)
        {
            return;
        }

        var now = await session.GetUtcNowAsync(cancellationToken).ConfigureAwait(false);
        var queue = await LeaseLine.LoadAsync(session, package.Id, now, this.settings, cancellationToken).ConfigureAwait(false);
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

    private static string Describe(string? version, string? commit, bool hotfix) =>
        $"{version ?? "none"}{(commit == null ? string.Empty : $" ({commit})")}{(hotfix ? ", a hotfix" : string.Empty)}";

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
        Func<LeaseLine, LeaseRecord, PackageRecord, LeaseRecord> change,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(holder);
        var (_, key) = NextVersionService.Resolve(this.ecosystems, ecosystem, name);
        await using var session = await this.store.BeginAsync(cancellationToken).ConfigureAwait(false);
        var package = await session.LockExistingPackageAsync(key, cancellationToken).ConfigureAwait(false)
            ?? throw new VersioningException(VersioningError.LeaseNotFound, $"{key} has no lease {id}.");
        var now = await session.GetUtcNowAsync(cancellationToken).ConfigureAwait(false);
        var queue = await LeaseLine.LoadAsync(session, package.Id, now, this.settings, cancellationToken).ConfigureAwait(false);
        var lease = queue.Find(id)
            ?? await session.FindLeaseAsync(package.Id, id, cancellationToken).ConfigureAwait(false)
            ?? throw new VersioningException(VersioningError.LeaseNotFound, $"{key} has no lease {id}.");
        CheckOwner(lease, holder, key);
        if (!lease.IsLive && needsLive)
        {
            await queue.SaveAsync(session, cancellationToken).ConfigureAwait(false);
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            throw new VersioningException(VersioningError.LeaseEnded, $"The lease {id} of {key} has ended ({lease.EndReason?.ToString().ToLowerInvariant()}).");
        }

        var updated = change(queue, lease, package);
        await queue.SaveAsync(session, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new LeaseView(updated, queue.Find(id) is { } current ? queue.Position(current) : 0, PatchSteps.For(package.Scheme, package.PatchStep));
    }
}
