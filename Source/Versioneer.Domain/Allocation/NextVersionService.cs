// --------------------------------------------------------------------------------------------------------------------
// <copyright file="NextVersionService.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Allocation;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Leases;
using Versioneer.Domain.Versioning;

/// <summary>
/// Serves <c>versions:next</c> and <c>versions:record</c>: locks the package, applies its scheme and the line and bump
/// rules, computes the version from the allocated and observed versions, and records stable allocations. Everything
/// happens in one transaction, so it is safe across any number of server instances (plan §3, §12.1, ADR 0010). A
/// stable request either names the package's lease its caller holds, and bumps from the release base stored on it, or
/// takes no lease and fails while another run holds one (ADR 0022). A <c>three-part</c> package counts its ordinary
/// patches in its patch step, and a lease marked as a hotfix gets the next patch in its release base's room (ADR 0023);
/// a prerelease without a lease that names a hotfix base previews that patch with its label.
/// </summary>
public sealed class NextVersionService
{
    /// <summary>How long a caller refused with <see cref="VersioningError.LeaseHeld"/> is asked to wait.</summary>
    public static readonly TimeSpan LeaseHeldRetryAfter = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromHours(1);
    private readonly IVersionStore store;
    private readonly EcosystemRegistry ecosystems;
    private readonly LeaseSettings leases;

    /// <summary>Initializes a new instance of the <see cref="NextVersionService"/> class.</summary>
    /// <param name="store">The version store.</param>
    /// <param name="ecosystems">The ecosystems.</param>
    /// <param name="leases">The lease times; <see cref="LeaseSettings.Default"/> when <c>null</c>.</param>
    public NextVersionService(IVersionStore store, EcosystemRegistry ecosystems, LeaseSettings? leases = null)
    {
        this.store = store;
        this.ecosystems = ecosystems;
        this.leases = leases ?? LeaseSettings.Default;
    }

    /// <summary>Validates a scheme name for an ecosystem.</summary>
    /// <param name="value">The scheme name, or <c>null</c>.</param>
    /// <param name="ecosystem">The ecosystem.</param>
    /// <returns>The scheme, or <c>null</c>.</returns>
    /// <exception cref="VersioningException">The scheme is invalid or not supported by the ecosystem.</exception>
    public static VersioningScheme? ParseScheme(string? value, IEcosystem ecosystem)
    {
        ArgumentNullException.ThrowIfNull(ecosystem);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!VersioningScheme.TryParse(value, out var scheme, out var error))
        {
            throw new VersioningException(VersioningError.InvalidRequest, error);
        }

        if (!ecosystem.SupportsScheme(scheme))
        {
            throw new VersioningException(
                VersioningError.SchemeNotSupportedForEcosystem,
                $"{ecosystem.Name} doesn't support {scheme}: its versions have exactly three parts.");
        }

        return scheme;
    }

    /// <summary>Gets the next version in the package's scheme.</summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The result.</returns>
    /// <exception cref="VersioningException">The request can't be served.</exception>
    public async Task<NextVersionResult> NextAsync(NextVersionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (ecosystem, key) = this.Resolve(request.Ecosystem, request.Name);
        var requestedScheme = ParseScheme(request.Scheme, ecosystem);
        NuGetVersion? baseVersion = null;
        if (!string.IsNullOrEmpty(request.Base) && !NuGetVersion.TryParse(request.Base, out baseVersion))
        {
            throw new VersioningException(VersioningError.InvalidRequest, $"The base version '{request.Base}' isn't a version.");
        }

        var commit = CommitSha.Normalize(request.Commit);
        if (request.LeaseId != null && !request.IsStable)
        {
            throw new VersioningException(VersioningError.InvalidRequest, "A lease is for stable versions; a prerelease takes none.");
        }

        var hotfixBase = ParseHotfixBase(request);

        await using var session = await this.store.BeginAsync(cancellationToken).ConfigureAwait(false);
        var package = await session.LockPackageAsync(key, request.AccountId, cancellationToken).ConfigureAwait(false);
        var now = await session.GetUtcNowAsync(cancellationToken).ConfigureAwait(false);
        var queue = await LeaseLine.LoadAsync(session, package.Id, now, this.leases, cancellationToken).ConfigureAwait(false);
        var holder = new LeaseHolder(request.Actor ?? string.Empty, null, NullIfEmpty(request.RunIdentity));

        // A re-run of the same CI run gets the same version back, even if the line has moved since (plan §3.4); its
        // lease has done its work then.
        if (request.IsStable && !string.IsNullOrEmpty(request.RunIdentity))
        {
            var previous = await session.FindAllocationByRunAsync(package.Id, request.RunIdentity, cancellationToken).ConfigureAwait(false);
            if (previous != null)
            {
                var wasHotfix = request.LeaseId is { } own && queue.Held is { Hotfix: true } held && held.Id == own;
                await EndOwnLeaseAsync(session, queue, request.LeaseId, holder, previous.Id, cancellationToken).ConfigureAwait(false);
                return Reused(previous, package) with { Hotfix = wasHotfix };
            }
        }

        var lease = request.IsStable ? CheckLease(queue, request.LeaseId, holder, key) : null;
        var scheme = await EnsureSchemeAsync(session, key, package, requestedScheme, cancellationToken).ConfigureAwait(false);
        var mode = scheme.CountingMode;
        var step = PatchSteps.For(scheme, package.PatchStep);
        var requestedBump = request.Bump;
        if (!scheme.ManualLine)
        {
            // vnr conclude passes the version analysis' bump whatever the scheme (ADR 0022); with a lease whose release
            // base is set, a line that follows the date ignores it (and a configured base) instead of failing the build.
            if (lease is { BaseSet: true })
            {
                requestedBump = Bump.None;
                baseVersion = null;
            }

            if (baseVersion != null || requestedBump != Bump.None)
            {
                throw new VersioningException(
                    VersioningError.OperationNotSupportedForScheme,
                    $"{key} uses {scheme}, whose line follows the date. Leave out the base and the bump.");
            }

            baseVersion = scheme.Pattern!.LineAt(now).ToVersion();
        }

        // With a lease whose release base is set, the bump applies to that base (ADR 0022); in three-part every stable
        // build gets the next patch anyway, so patch is none there. A hotfix stays in the base's line (ADR 0023).
        var bump = requestedBump;
        NuGetVersion? releaseBase = null;
        var hotfix = false;
        LinePlan plan;
        if (lease is { BaseSet: true, Hotfix: true } && !scheme.ManualLine)
        {
            throw new VersioningException(VersioningError.HotfixNotAllowed, $"{key} uses {scheme}, whose line follows the date: it has no room for hotfixes.");
        }

        if (lease is { BaseSet: true } && scheme.ManualLine)
        {
            bump = bump == Bump.Patch && mode == VersioningMode.AutomaticLatestPatch ? Bump.None : bump;
            if (lease.BaseVersion != null)
            {
                releaseBase = NuGetVersion.Parse(lease.BaseVersion);
                if (lease.Hotfix)
                {
                    CheckHotfix(key, scheme, step, releaseBase, bump);
                    hotfix = true;
                    bump = Bump.None;
                    plan = LinePlanner.PlanFromRelease(mode, package.CurrentLine, package.LastBump, releaseBase, bump, now);
                    await CheckHotfixRoomAsync(session, key, package.Id, releaseBase, step, false, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    plan = LinePlanner.PlanFromRelease(mode, package.CurrentLine, package.LastBump, releaseBase, bump, now);
                    await CheckInOrderAsync(session, key, package.Id, plan.TargetLine, releaseBase, step, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                await CheckNoReleaseAsync(session, key, package.Id, cancellationToken).ConfigureAwait(false);
                plan = await PlanAsync(session, package, mode, baseVersion, bump, true, now, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (hotfixBase != null && await IsHotfixPreviewAsync(session, key, package, scheme, step, hotfixBase, baseVersion, bump, cancellationToken).ConfigureAwait(false))
        {
            // A prerelease of a hotfix branch previews the base's next patch (ADR 0023); it never moves the line.
            releaseBase = hotfixBase;
            hotfix = true;
            plan = new LinePlan(hotfixBase, Line.Of(hotfixBase, mode), false, package.CurrentLine, false, package.LastBump);
        }
        else
        {
            plan = await PlanAsync(session, package, mode, baseVersion, bump, request.IsStable, now, cancellationToken).ConfigureAwait(false);
        }

        if (plan.Allocates)
        {
            await CheckRateLimitAsync(session, package, plan.TargetLine, now, cancellationToken).ConfigureAwait(false);
        }

        var buildDateTime = TruncateToSeconds(now);
        var lastPrereleaseAt = package.LastPrereleaseAt;
        if (!request.IsStable)
        {
            // The {DateTime} label has one-second resolution; push a colliding timestamp forward (plan §3.5).
            if (lastPrereleaseAt.HasValue && buildDateTime <= lastPrereleaseAt.Value)
            {
                buildDateTime = lastPrereleaseAt.Value.AddSeconds(1);
            }

            lastPrereleaseAt = buildDateTime;
        }

        // A hotfix is the release base's next patch, the first free one in its room (checked above).
        var input = new VersionInput(
            hotfix ? VersioningMode.AlwaysIncrementPatch : mode,
            hotfix ? releaseBase! : plan.BaseVersion,
            request.IsStable,
            request.Stage,
            request.PrereleaseFormat,
            request.Prefix,
            request.Postfix,
            request.Metadata,
            request.MetadataFormat,
            request.Parameter);
        var known = await session.GetKnownVersionsAsync(package.Id, plan.BaseVersion.Major, plan.BaseVersion.Minor, cancellationToken).ConfigureAwait(false);
        if (releaseBase != null && plan.TargetLine.Contains(releaseBase))
        {
            // The release base may be a tag Versioneer never saw; the next version in its line is above it either way.
            known = [.. known, releaseBase];
        }

        var version = VersionCalculator.Calculate(input, known, buildDateTime, step);
        var fullVersion = version.ToFullString();
        if (!ecosystem.IsValidVersion(fullVersion))
        {
            throw new VersioningException(
                VersioningError.InvalidVersion,
                $"'{fullVersion}' isn't a valid {ecosystem.Name} version. Check the prerelease format and postfix for invalid characters.");
        }

        if (plan.Allocates)
        {
            var allocation = new AllocationRecord(package.Id, plan.TargetLine, version, request.Stage, bump, NullIfEmpty(request.RunIdentity), request.Actor, now, commit);
            var allocationId = await session.AddAllocationAsync(allocation, cancellationToken).ConfigureAwait(false);
            if (lease != null)
            {
                queue.End(lease, LeaseEndReason.Allocated, allocationId);
            }
        }

        await queue.SaveAsync(session, cancellationToken).ConfigureAwait(false);

        if (plan.CurrentLine != package.CurrentLine || plan.LastBump != package.LastBump || lastPrereleaseAt != package.LastPrereleaseAt)
        {
            await session.UpdatePackageAsync(package.Id, plan.CurrentLine, plan.LastBump, lastPrereleaseAt, cancellationToken).ConfigureAwait(false);
        }

        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new NextVersionResult(
            version.ToNormalizedString(),
            fullVersion,
            scheme.Name,
            plan.TargetLine.ToString(),
            plan.CurrentLine?.ToString(),
            plan.Allocates,
            false,
            plan.LineMoved,
            plan.Allocates ? commit : null,
            hotfix);
    }

    /// <summary>
    /// Records a stable version the client chose (SPP's <c>forceVersion</c>), so the counter counts it at once
    /// (<c>versions:record</c>, ADR 0010). Moves the current line up if the version's line is above it.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The result.</returns>
    /// <exception cref="VersioningException">The request can't be served.</exception>
    public async Task<NextVersionResult> RecordAsync(RecordVersionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (ecosystem, key) = this.Resolve(request.Ecosystem, request.Name);
        var requestedScheme = ParseScheme(request.Scheme, ecosystem);
        if (!NuGetVersion.TryParse(request.Version, out var version))
        {
            throw new VersioningException(VersioningError.InvalidRequest, $"'{request.Version}' isn't a version.");
        }

        if (version.IsPrerelease)
        {
            throw new VersioningException(VersioningError.InvalidRequest, "Only stable versions are recorded. Prereleases are previews and don't count.");
        }

        if (!string.IsNullOrEmpty(request.Metadata) && !version.HasMetadata)
        {
            version = VersionCalculator.CreateVersion(version.Major, version.Minor, version.Patch, version.Revision, null, request.Metadata);
        }

        var fullVersion = version.ToFullString();
        if (!ecosystem.IsValidVersion(fullVersion))
        {
            throw new VersioningException(VersioningError.InvalidVersion, $"'{fullVersion}' isn't a valid {ecosystem.Name} version.");
        }

        var commit = CommitSha.Normalize(request.Commit);

        await using var session = await this.store.BeginAsync(cancellationToken).ConfigureAwait(false);
        var package = await session.LockPackageAsync(key, request.AccountId, cancellationToken).ConfigureAwait(false);
        var now = await session.GetUtcNowAsync(cancellationToken).ConfigureAwait(false);
        var queue = await LeaseLine.LoadAsync(session, package.Id, now, this.leases, cancellationToken).ConfigureAwait(false);
        var holder = new LeaseHolder(request.Actor ?? string.Empty, null, NullIfEmpty(request.RunIdentity));
        if (!string.IsNullOrEmpty(request.RunIdentity))
        {
            var previous = await session.FindAllocationByRunAsync(package.Id, request.RunIdentity, cancellationToken).ConfigureAwait(false);
            if (previous != null)
            {
                if (VersionComparer.Version.Equals(previous.Version, version))
                {
                    await EndOwnLeaseAsync(session, queue, request.LeaseId, holder, previous.Id, cancellationToken).ConfigureAwait(false);
                    return Reused(previous, package);
                }

                throw new VersioningException(
                    VersioningError.VersionExists,
                    $"This CI run already got {previous.Version.ToNormalizedString()} for {key}; a run gets one stable version.");
            }
        }

        var lease = CheckLease(queue, request.LeaseId, holder, key);
        var scheme = await EnsureSchemeAsync(session, key, package, requestedScheme, cancellationToken).ConfigureAwait(false);
        if (!scheme.Fits(version))
        {
            throw new VersioningException(VersioningError.VersionNotInScheme, $"{version.ToNormalizedString()} doesn't fit {key}'s scheme {scheme}.");
        }

        var line = scheme.LineOf(version);
        if (!scheme.ManualLine && line > scheme.Pattern!.LineAt(now))
        {
            throw new VersioningException(VersioningError.VersionNotInScheme, $"{version.ToNormalizedString()} is in a future period of {scheme}.");
        }

        if (await session.VersionExistsAsync(package.Id, version, cancellationToken).ConfigureAwait(false))
        {
            throw new VersioningException(VersioningError.VersionExists, $"{version.ToNormalizedString()} already exists for {key}.");
        }

        await CheckRateLimitAsync(session, package, line, now, cancellationToken).ConfigureAwait(false);
        var current = package.CurrentLine?.For(scheme.CountingMode);
        var lineMoved = current == null || line > current.Value;
        var allocation = new AllocationRecord(package.Id, line, version, request.Stage ?? "record", Bump.None, NullIfEmpty(request.RunIdentity), request.Actor, now, commit);
        var allocationId = await session.AddAllocationAsync(allocation, cancellationToken).ConfigureAwait(false);
        if (lease != null)
        {
            queue.End(lease, LeaseEndReason.Allocated, allocationId);
        }

        await queue.SaveAsync(session, cancellationToken).ConfigureAwait(false);
        if (lineMoved)
        {
            await session.UpdatePackageAsync(package.Id, line, package.LastBump, package.LastPrereleaseAt, cancellationToken).ConfigureAwait(false);
        }

        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new NextVersionResult(
            version.ToNormalizedString(),
            fullVersion,
            scheme.Name,
            line.ToString(),
            (lineMoved ? line : package.CurrentLine)?.ToString(),
            true,
            false,
            lineMoved,
            commit);
    }

    /// <summary>Resolves the ecosystem and the package key.</summary>
    /// <param name="ecosystemName">The ecosystem name.</param>
    /// <param name="name">The package name.</param>
    /// <returns>The ecosystem and the key.</returns>
    /// <exception cref="VersioningException">The ecosystem is unknown or the name invalid.</exception>
    public (IEcosystem Ecosystem, PackageKey Key) Resolve(string ecosystemName, string name) => Resolve(this.ecosystems, ecosystemName, name);

    /// <summary>Resolves the ecosystem and the package key.</summary>
    /// <param name="ecosystems">The ecosystems.</param>
    /// <param name="ecosystemName">The ecosystem name.</param>
    /// <param name="name">The package name.</param>
    /// <returns>The ecosystem and the key.</returns>
    /// <exception cref="VersioningException">The ecosystem is unknown or the name invalid.</exception>
    internal static (IEcosystem Ecosystem, PackageKey Key) Resolve(EcosystemRegistry ecosystems, string ecosystemName, string name)
    {
        if (!ecosystems.TryGet(ecosystemName, out var ecosystem))
        {
            throw new VersioningException(VersioningError.UnknownEcosystem, $"Unknown ecosystem '{ecosystemName}'.");
        }

        if (!ecosystem.TryNormalizeName(name, out var normalizedName))
        {
            throw new VersioningException(VersioningError.InvalidPackageName, $"'{name}' isn't a valid {ecosystem.Name} package name.");
        }

        return (ecosystem, new PackageKey(ecosystem.Name, name, normalizedName));
    }

    /// <summary>
    /// Checks the lease of a stable request (ADR 0022): a named lease must be the package's live held lease and the
    /// caller's (<see cref="VersioningError.LeaseLost"/> otherwise); without one, another run's held lease refuses the
    /// request (<see cref="VersioningError.LeaseHeld"/>), while the caller's own lets it through.
    /// </summary>
    private static LeaseRecord? CheckLease(LeaseLine queue, Guid? leaseId, LeaseHolder holder, PackageKey key)
    {
        var held = queue.Held;
        if (leaseId is not { } id)
        {
            if (held != null && !held.IsOwnedBy(holder))
            {
                throw new VersioningException(
                    VersioningError.LeaseHeld,
                    $"Another run holds the lease of {key} ({held.HolderRepository ?? held.HolderSubject}, since {held.AcquiredAt:u}); stable versions wait for it. Try again later.")
                {
                    RetryAfter = LeaseHeldRetryAfter,
                };
            }

            return null;
        }

        if (held?.Id == id && held.IsOwnedBy(holder))
        {
            return held;
        }

        var lease = queue.Find(id);
        string why;
        if (lease == null)
        {
            why = "it isn't a live lease of the package";
        }
        else if (!lease.IsOwnedBy(holder))
        {
            why = "it belongs to another run";
        }
        else
        {
            why = lease.State == LeaseState.Waiting ? "it is still waiting" : $"it ended ({lease.EndReason?.ToString().ToLowerInvariant()})";
        }

        throw new VersioningException(
            VersioningError.LeaseLost,
            $"The lease {id} of {key} can't be used: {why}. Prepare again (vnr prepare) to take a new lease and find the release base again.");
    }

    /// <summary>Ends the caller's held lease after a re-run got its version back, and saves the queue.</summary>
    private static async Task EndOwnLeaseAsync(IVersionStoreSession session, LeaseLine queue, Guid? leaseId, LeaseHolder holder, long? allocationId, CancellationToken cancellationToken)
    {
        if (leaseId is { } id && queue.Held is { } held && held.Id == id && held.IsOwnedBy(holder))
        {
            queue.End(held, LeaseEndReason.Allocated, allocationId);
        }

        await queue.SaveAsync(session, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Refuses a version that would continue a line another history continued already (ADR 0022): a stable allocation
    /// in the target's <c>Major.Minor</c> above the release base can't be on the build's history, since the base is
    /// the highest stable version on it. Hotfixes of the base, in its room, don't count (ADR 0023): main continues
    /// above them. With patch step 1 the room is empty.
    /// </summary>
    private static async Task CheckInOrderAsync(IVersionStoreSession session, PackageKey key, long packageId, Line target, NuGetVersion releaseBase, int step, CancellationToken cancellationToken)
    {
        var allocated = await session.GetAllocatedVersionsAsync(packageId, target.Major, target.Minor, cancellationToken).ConfigureAwait(false);
        var above = allocated
            .Where(x => VersionComparer.Version.Compare(x, releaseBase) > 0 && !PatchSteps.IsInRoom(x, releaseBase, step))
            .Order(VersionComparer.Version)
            .ToList();
        if (above.Count > 0)
        {
            var listed = string.Join(", ", above.Take(5).Select(x => x.ToNormalizedString())) + (above.Count > 5 ? " and more" : string.Empty);
            throw new VersioningException(
                VersioningError.OutOfOrder,
                $"{key} has {listed} in line {target.Major}.{target.Minor}, above the release base {releaseBase.ToNormalizedString()}: another history continued that line, so this build would release out of order. Build from a commit that contains them, or bump to a new line.");
        }
    }

    /// <summary>
    /// Checks that a hotfix of the release base can be made (ADR 0023): the package's patch step leaves room, and the
    /// build doesn't ask for a new line, since a hotfix can only be a patch.
    /// </summary>
    private static void CheckHotfix(PackageKey key, VersioningScheme scheme, int step, NuGetVersion releaseBase, Bump bump)
    {
        if (step == PatchSteps.Default)
        {
            throw new VersioningException(
                VersioningError.HotfixNotAllowed,
                $"{key} counts {scheme} patches in steps of 1, which leaves no room for a hotfix of {releaseBase.ToNormalizedString()}. Release an ordinary patch from main, or set the package's patch step to 10 or 100.");
        }

        if (bump is Bump.Minor or Bump.Major)
        {
            throw new VersioningException(
                VersioningError.HotfixNotAllowed,
                $"A hotfix can only be a patch: this build is a hotfix of {releaseBase.ToNormalizedString()} but asks for a {bump.ToString().ToLowerInvariant()} bump. Release the new line from main, or leave the bump out (the version analysis can run with sva --max-bump patch). If this build continues the line (it is main), prepare it with vnr prepare --hotfix false to bump to a new line.");
        }
    }

    /// <summary>
    /// Reads the hotfix base of a prerelease without a lease (ADR 0023): a stable request can't carry one, since a
    /// stable hotfix takes the release base stored on the package's lease.
    /// </summary>
    private static NuGetVersion? ParseHotfixBase(NextVersionRequest request)
    {
        if (string.IsNullOrEmpty(request.HotfixBase))
        {
            if (!string.IsNullOrEmpty(request.HotfixBaseCommit))
            {
                throw new VersioningException(VersioningError.InvalidRequest, "'hotfixBaseCommit' needs 'hotfixBase', the version it is the commit of.");
            }

            return null;
        }

        if (request.IsStable)
        {
            throw new VersioningException(
                VersioningError.InvalidRequest,
                "A stable request can't carry a hotfix base: a stable hotfix takes the release base stored on the package's lease (vnr prepare). The hotfix base is for prereleases.");
        }

        if (!NuGetVersion.TryParse(request.HotfixBase, out var hotfixBase) || hotfixBase.IsPrerelease)
        {
            throw new VersioningException(VersioningError.InvalidRequest, $"The hotfix base '{request.HotfixBase}' isn't a stable version.");
        }

        if (!string.IsNullOrEmpty(request.HotfixBaseCommit) && !CommitSha.TryNormalize(request.HotfixBaseCommit, out _))
        {
            throw new VersioningException(VersioningError.InvalidRequest, $"'hotfixBaseCommit' must be a full commit name, 40 or 64 hex digits; '{request.HotfixBaseCommit}' isn't.");
        }

        return hotfixBase;
    }

    /// <summary>
    /// Decides a prerelease that names a hotfix base A (ADR 0023): it previews A's next patch when the package's step
    /// leaves room (<see cref="VersioningError.HotfixNotAllowed"/> otherwise), and the room is neither full nor taken by a
    /// stable version. A minor or major bump, or a base in a line above A's, isn't refused: the prerelease is an ordinary
    /// preview of the new line (stable refuses, prereleases are previews). Neither is a base that isn't a known stable
    /// version of the package (one only a git tag knows): the prerelease is an ordinary preview.
    /// </summary>
    /// <returns><c>true</c> for a hotfix preview, <c>false</c> for an ordinary preview.</returns>
    private static async Task<bool> IsHotfixPreviewAsync(
        IVersionStoreSession session,
        PackageKey key,
        PackageRecord package,
        VersioningScheme scheme,
        int step,
        NuGetVersion hotfixBase,
        NuGetVersion? baseVersion,
        Bump bump,
        CancellationToken cancellationToken)
    {
        var name = hotfixBase.ToNormalizedString();
        if (scheme.Kind != SchemeKind.ThreePart)
        {
            throw new VersioningException(VersioningError.HotfixNotAllowed, $"{key} uses {scheme}, which has no room for hotfixes: only {VersioningScheme.ThreePartName} counts patches in steps. Build the prerelease with --hotfix false.");
        }

        if (step == PatchSteps.Default)
        {
            throw new VersioningException(
                VersioningError.HotfixNotAllowed,
                $"{key} counts {scheme} patches in steps of 1, which leaves no room for a hotfix of {name}. Build the prerelease with --hotfix false, or set the package's patch step to 10 or 100.");
        }

        var mode = scheme.CountingMode;
        if (bump is Bump.Minor or Bump.Major || (baseVersion != null && Line.Of(baseVersion, mode) > Line.Of(hotfixBase, mode)))
        {
            return false;
        }

        if (!await session.VersionExistsAsync(package.Id, hotfixBase, cancellationToken).ConfigureAwait(false))
        {
            // A base only a git tag knows (vnr's tag fallback) isn't refused: the prerelease previews an ordinary
            // build, and vnr warns that the tags need importing (the user's decision, 2026-12-20).
            return false;
        }

        await CheckHotfixRoomAsync(session, key, package.Id, hotfixBase, step, true, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Refuses a hotfix when the release base's room is full, or already holds a stable version, allocated or observed
    /// (ADR 0023): that is another hotfix of the same release, from a history that doesn't contain this build.
    /// Prereleases in the room don't count.
    /// </summary>
    private static async Task CheckHotfixRoomAsync(IVersionStoreSession session, PackageKey key, long packageId, NuGetVersion releaseBase, int step, bool preview, CancellationToken cancellationToken)
    {
        var name = releaseBase.ToNormalizedString();
        var wayOut = preview
            ? "If this build isn't a hotfix, build it with --hotfix false."
            : $"If this build is main, merge the history that released above {name}, or prepare it with vnr prepare --hotfix false and bump to a new line.";
        var boundary = PatchSteps.Boundary(releaseBase.Patch, step);
        if (PatchSteps.IsRoomFull(releaseBase, step))
        {
            throw new VersioningException(
                VersioningError.HotfixRoomFull,
                $"The room of {name} is full: its next patch, {releaseBase.Major}.{releaseBase.Minor}.{boundary}, is the next ordinary patch with step {step}. Release an ordinary patch or a minor from main instead. {wayOut}");
        }

        var known = await session.GetKnownVersionsAsync(packageId, releaseBase.Major, releaseBase.Minor, cancellationToken).ConfigureAwait(false);
        var taken = known.Where(x => !x.IsPrerelease && PatchSteps.IsInRoom(x, releaseBase, step)).Distinct(VersionComparer.Version).Order(VersionComparer.Version).ToList();
        if (taken.Count > 0)
        {
            var listed = string.Join(", ", taken.Take(5).Select(x => x.ToNormalizedString())) + (taken.Count > 5 ? " and more" : string.Empty);
            throw new VersioningException(
                VersioningError.HotfixRoomTaken,
                $"{key} has {listed} in the room of {name} ({releaseBase.Major}.{releaseBase.Minor}.{releaseBase.Patch + 1} to {releaseBase.Major}.{releaseBase.Minor}.{boundary - 1}): another hotfix of {name} was released from a history that doesn't contain this build. Build the hotfix from a commit that contains {listed}, or release an ordinary patch or a minor from main. {wayOut}");
        }
    }

    /// <summary>A build without a release base on its history may only release when the package has no stable allocation (ADR 0022).</summary>
    private static async Task CheckNoReleaseAsync(IVersionStoreSession session, PackageKey key, long packageId, CancellationToken cancellationToken)
    {
        if (await session.HasStableAllocationAsync(packageId, cancellationToken).ConfigureAwait(false))
        {
            throw new VersioningException(
                VersioningError.OutOfOrder,
                $"{key} has releases but none is in this commit's history: import the tags with their commits (vnr import --from git), or record the versions with their commits.");
        }
    }

    private static async Task<LinePlan> PlanAsync(
        IVersionStoreSession session,
        PackageRecord package,
        VersioningMode mode,
        NuGetVersion? baseVersion,
        Bump bump,
        bool isStable,
        DateTime now,
        CancellationToken cancellationToken)
    {
        // A repeated bump continues the line while nothing in it is seen on an expected feed, without a time limit; but
        // only once the feeds have shown they see the package's versions. Until then, and for packages without an
        // expected feed, it continues the line within 24 hours of the last bump (plan §3.3, ADR 0017).
        var continueRepeatedBump = false;
        if (LinePlanner.IsRepeatedBump(mode, package.CurrentLine, package.LastBump, bump))
        {
            continueRepeatedBump = package.HasExpectedFeed && await session.IsAnyStableVersionSeenAsync(package.Id, cancellationToken).ConfigureAwait(false)
                ? !await session.IsStableVersionSeenAsync(package.Id, package.CurrentLine!.Value.For(mode), cancellationToken).ConfigureAwait(false)
                : now - package.LastBump!.At < LinePlanner.RetriedBumpWindow;
        }

        return LinePlanner.Plan(mode, package.CurrentLine, package.LastBump, baseVersion, bump, isStable, continueRepeatedBump, now);
    }

    private static async Task<VersioningScheme> EnsureSchemeAsync(
        IVersionStoreSession session,
        PackageKey key,
        PackageRecord package,
        VersioningScheme? requested,
        CancellationToken cancellationToken)
    {
        if (package.Scheme is { } existing)
        {
            if (requested != null && requested != existing)
            {
                throw new VersioningException(VersioningError.SchemeMismatch, $"{key} uses {existing}, but the request says {requested}.");
            }

            return existing;
        }

        if (requested == null)
        {
            throw new VersioningException(
                VersioningError.SchemeRequired,
                $"{key} has no scheme yet. Send 'scheme': {VersioningScheme.ThreePartName}, {VersioningScheme.FourPartName} or {VersioningScheme.CalendarPrefix}<pattern>.");
        }

        await session.SetSchemeAsync(package.Id, requested, cancellationToken).ConfigureAwait(false);
        return requested;
    }

    private static async Task CheckRateLimitAsync(IVersionStoreSession session, PackageRecord package, Line line, DateTime now, CancellationToken cancellationToken)
    {
        var recent = await session.CountStableAllocationsAsync(package.Id, line, now - RateLimitWindow, cancellationToken).ConfigureAwait(false);
        if (recent >= package.StableAllocationsPerHour)
        {
            throw new VersioningException(
                VersioningError.RateLimited,
                $"Line {line} has had {recent} stable allocations in the last hour (limit {package.StableAllocationsPerHour}).");
        }
    }

    private static NextVersionResult Reused(AllocationRecord previous, PackageRecord package) => new(
        previous.Version.ToNormalizedString(),
        previous.Version.ToFullString(),
        package.Scheme?.Name ?? VersioningScheme.ThreePartName,
        previous.Line.ToString(),
        package.CurrentLine?.ToString(),
        true,
        true,
        false,
        previous.Commit);

    private static DateTime TruncateToSeconds(DateTime value) =>
        new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
