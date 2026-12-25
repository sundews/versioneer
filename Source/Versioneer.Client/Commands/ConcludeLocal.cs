// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ConcludeLocal.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Versioneer.Client.Api;
using Versioneer.Client.Configuration;
using Versioneer.Client.Output;
using Versioneer.Client.ReleaseStore;
using Versioneer.Client.Runs;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Versioning;

/// <summary>
/// The numbering of <c>vnr conclude</c>, also for the built-in stage <c>none</c> (ADR 0024): the version comes from
/// the release tags and pending markers in git, not from the server. A stable version is numbered under the lease
/// <c>vnr prepare</c> took, after a fetch: the lease is renewed as a fence, the version is reserved as a create-only
/// pending marker and read back, and the lease is released. A re-run of a run that reserved a version gets it back. A
/// prerelease (and <c>none</c>) takes no lease, pushes nothing and asks the server nothing.
/// </summary>
internal static class ConcludeLocal
{
    /// <summary>How long the lease must still live after the fence's renewal.</summary>
    public static readonly TimeSpan FenceMargin = TimeSpan.FromSeconds(60);

    /// <summary>Numbers the build.</summary>
    /// <param name="session">The session.</param>
    /// <param name="options">The options.</param>
    /// <param name="stage">The stage.</param>
    /// <param name="leaseId">The lease of <c>vnr prepare</c>, or <c>null</c> for <c>none</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    /// <exception cref="FormatException">The build can't be numbered, or the version can't be reserved.</exception>
    public static async Task<int> RunAsync(Session session, ConcludeOptions options, StageMatch stage, Guid? leaseId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(stage);
        var hotfixOption = Hotfixes.Parse(options.Hotfix);
        var package = session.Package(options.Package);
        var (scheme, ecosystem, step) = LocalReleases.Scheme(session.Config, options.Scheme, package);
        var run = RunIdentity.Resolve(session.Run, options.Run, options.RunAttempt);
        var releases = LocalReleases.Create(session, options.TagPattern, options.Remote);
        var (commit, commitSource) = await Builds.CommitWithSourceAsync(session, options.Commit, cancellationToken).ConfigureAwait(false);

        // A stable stage numbers with the lease of vnr prepare; a prerelease needs none (ADR 0022).
        Guid? held = null;
        if (leaseId is { } id && stage.IsStable)
        {
            held = id;
        }
        else if (leaseId is { } unneeded)
        {
            session.Log($"vnr: warning: {stage.Name} builds prereleases, which need no lease; releasing the lease {unneeded}.");
            await Leases.ReleaseAsync(session, package, unneeded).ConfigureAwait(false);
        }
        else if (stage.IsStable)
        {
            throw new FormatException($"{stage.Name} builds stable versions, which are reserved under the lease vnr prepare takes, but --lease is '{Leases.None}'. Run vnr prepare with the same stage, and pass its lease.");
        }

        // A forced stable version is reserved as given, as vnr record did (ADR 0020): no bump, analysis or base is read,
        // and the outputs and the marker carry the bump none.
        DetectedBump? bump = null;
        string? analyzedBase = null;
        NuGetVersion? configuredBase = null;
        if (held != null && Builds.OptionValue(options.ForceVersion) is { } forceVersion)
        {
            LogForced(session, options, stage, forceVersion);
        }
        else
        {
            (bump, analyzedBase) = await BumpAsync(session, options, scheme, stage, held != null, cancellationToken).ConfigureAwait(false);
            configuredBase = scheme.Kind == SchemeKind.Calendar ? null : ParseBase(Builds.Base(session, options.Base));
        }

        // Before a version is reserved: a manifest that can't be written would leave the version's marker behind.
        Builds.CheckManifests(session, options.Write);
        var numbering = new Numbering(session, options, stage, package, scheme, ecosystem, step, hotfixOption, run, releases, bump, analyzedBase, configuredBase);
        return held is { } heldLease
            ? await numbering.StableAsync(heldLease, commit, commitSource, cancellationToken).ConfigureAwait(false)
            : await numbering.PrereleaseAsync(commit, commitSource, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the bump of an sva result file (<c>--analysis</c>, choice C6): a missing file is no bump, <c>bump</c>
    /// <c>null</c> or <c>none</c> is none, and a bump beyond sva's <c>--max-bump</c> (<c>bumpAllowed: false</c>) is refused.
    /// A stable build is also refused when sva couldn't compare a public API, since its bump may be too low then.
    /// </summary>
    /// <param name="path">The file's full path.</param>
    /// <param name="displayPath">The path for messages.</param>
    /// <param name="stable">Whether a stable version is numbered.</param>
    /// <param name="log">Logs.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The bump, or <c>null</c> for none, and the commit sva compared with, or <c>null</c> when it isn't known.</returns>
    /// <exception cref="FormatException">The file isn't an sva result, its bump isn't allowed, or it isn't sure enough for a stable version.</exception>
    internal static async Task<(DetectedBump? Bump, string? BaseCommit)> ReadAnalysisAsync(string path, string displayPath, bool stable, Action<string> log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(log);
        if (!File.Exists(path))
        {
            log($"No analysis result at {displayPath}: no bump.");
            return (null, null);
        }

        AnalysisResult? result;
        try
        {
            var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            result = JsonSerializer.Deserialize(text, ClientJsonContext.Default.AnalysisResult);
        }
        catch (JsonException exception)
        {
            throw new FormatException($"The analysis result {displayPath} isn't an sva result file: {exception.Message}", exception);
        }

        var baseCommit = result?.Base?.Commit;
        var bump = result?.Bump?.Trim().ToLowerInvariant();
        if (stable && bump != "major")
        {
            RequireComparedApi(result, displayPath);
        }

        if (bump is null or "" or "none")
        {
            return (null, baseCommit);
        }

        if (bump is not ("patch" or "minor" or "major"))
        {
            throw new FormatException($"The analysis result {displayPath} has the bump '{result!.Bump}', which isn't none, patch, minor or major.");
        }

        if (result!.BumpAllowed == false)
        {
            throw new FormatException($"The analysis' bump {bump} exceeds its --max-bump ({displayPath} says bumpAllowed: false): the change needs a bigger version step than the build allows. Raise --max-bump of sva, or undo the change.");
        }

        return (new DetectedBump(bump, $"the analysis {displayPath}"), baseCommit);
    }

    /// <summary>
    /// Refuses a result with a package whose public API sva couldn't compare: it only warns (SVA1003) and takes the
    /// changed declarations to leave the API as it is, so a breaking change would be released as a patch.
    /// </summary>
    private static void RequireComparedApi(AnalysisResult? result, string displayPath)
    {
        if (result?.Packages?.FirstOrDefault(x => x is { ApiCompared: false } && (!string.IsNullOrWhiteSpace(x.ApiNote) || x.ChangedDeclarations is { Count: > 0 })) is not { } package)
        {
            return;
        }

        var reason = string.IsNullOrWhiteSpace(package.ApiNote) ? $"changed declarations: {string.Join(", ", package.ChangedDeclarations!)}" : package.ApiNote.Trim();
        throw new FormatException($"The analysis couldn't compare the public API of {package.Id} (ApiNotCompared, {displayPath}), so its bump may be too low for a stable version: {reason}. Fix what stops the comparison, or give the version with --force-version.");
    }

    /// <summary>Logs that a stable version is forced, and which options it makes ignored.</summary>
    private static void LogForced(Session session, ConcludeOptions options, StageMatch stage, string forceVersion)
    {
        var ignored = new[]
            {
                (options.Bump, "--bump"),
                (options.BumpInput, "--bump-input"),
                (options.Analysis, "--analysis"),
                (options.Base, "--base"),
                (options.MetadataFormat ?? stage.MetadataFormat, "the metadata format"),
                (options.Parameter, "--parameter"),
            }
            .Where(x => !string.IsNullOrWhiteSpace(x.Item1))
            .Select(x => x.Item2)
            .ToList();
        session.Log($"Version forced to {forceVersion} in stage {stage.Name}: reserving it instead of numbering one{(ignored.Count > 0 ? $"; {string.Join(", ", ignored)} ignored" : string.Empty)}.");
    }

    /// <summary>Detects the bump and applies the scheme's rules to it.</summary>
    private static async Task<(DetectedBump? Bump, string? AnalyzedBase)> BumpAsync(Session session, ConcludeOptions options, VersioningScheme scheme, StageMatch stage, bool stable, CancellationToken cancellationToken)
    {
        DetectedBump? bump;
        string? analyzedBase = null;
        var fromAnalysis = false;
        if (Builds.OptionValue(options.Analysis) is { } analysis)
        {
            if (Builds.OptionValue(options.Bump) != null)
            {
                throw new FormatException("give --analysis or --bump, not both: --analysis reads the bump from the sva result file.");
            }

            (bump, analyzedBase) = await ReadAnalysisAsync(session.Context.FullPath(analysis), analysis, stable && scheme.Kind != SchemeKind.Calendar, session.Log, cancellationToken).ConfigureAwait(false);
            fromAnalysis = true;
        }
        else
        {
            var commitMessage = await Builds.CommitMessageAsync(session, options.BumpInput, session.Config.Bump, cancellationToken).ConfigureAwait(false);
            bump = BumpDetector.Detect(options.Bump, session.Config.Bump, session.Context.Environment, commitMessage);
        }

        // A line that follows the date ignores the analysis' bump on every stage, and any bump with the lease; an
        // explicit --bump on a prerelease still fails below, as before.
        if (bump != null && scheme.Kind == SchemeKind.Calendar && (fromAnalysis || stable))
        {
            session.Log($"Bump: {bump.Bump} from {bump.Source} is ignored on {scheme.Name}: the line follows the date.");
            bump = null;
        }

        var isPatch = bump != null && bump.Bump.Equals("patch", StringComparison.OrdinalIgnoreCase);
        if (isPatch && !stable && scheme.Kind == SchemeKind.ThreePart)
        {
            session.Log($"Bump: patch from {bump!.Source} is none on {scheme.Name}: {stage.Name} builds prereleases, which never move the line.");
            bump = null;
        }

        if (bump != null && !scheme.Bumps.Any(x => x.ToString().Equals(bump.Bump, StringComparison.OrdinalIgnoreCase)) && !(scheme.Kind == SchemeKind.ThreePart && isPatch))
        {
            throw new FormatException(scheme.Kind == SchemeKind.Calendar
                ? $"{scheme.Name} has no bumps: the line moves with the date. The bump came from {bump.Source}."
                : $"{scheme.Name} bumps {string.Join(", ", scheme.Bumps).ToLowerInvariant()}, not {bump.Bump}. The bump came from {bump.Source}.");
        }

        if (bump != null)
        {
            session.Log($"Bump: {bump.Bump}, from {bump.Source}.");
        }

        return (bump, analyzedBase);
    }

    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    private static NuGetVersion? ParseBase(string? value)
    {
        if (value == null)
        {
            return null;
        }

        return NuGetVersion.TryParse(value, out var parsed) ? parsed : throw new FormatException($"The base version '{value}' isn't a version.");
    }

    /// <summary>The numbering of one build.</summary>
    private sealed class Numbering(
        Session session,
        ConcludeOptions options,
        StageMatch stage,
        string package,
        VersioningScheme scheme,
        IEcosystem ecosystem,
        int step,
        HotfixOption hotfixOption,
        RunIdentity? run,
        LocalReleases releases,
        DetectedBump? bump,
        string? analyzedBase,
        NuGetVersion? configuredBase)
    {
        private Bump Bump => bump == null ? Bump.None : Enum.Parse<Bump>(bump.Bump, true);

        private string BumpName => bump?.Bump ?? "none";

        /// <summary>Numbers a stable build under the lease and reserves its version.</summary>
        public async Task<int> StableAsync(Guid leaseId, string? commit, string commitSource, CancellationToken cancellationToken)
        {
            var directory = session.Context.WorkingDirectory;
            await ReleaseBase.RequireHistoryAsync(releases.History, directory, cancellationToken).ConfigureAwait(false);
            if (commit == null || await releases.History.ResolveRevisionAsync(commit, cancellationToken).ConfigureAwait(false) == null)
            {
                throw new FormatException($"The commit{(commit == null ? string.Empty : $" {commit}")} ({commitSource}) isn't in this repository, so its release base can't be found.");
            }

            var loaded = await releases.LoadForStableAsync(commit, cancellationToken).ConfigureAwait(false);
            var catalog = loaded.Catalog;
            var forceVersion = Builds.OptionValue(options.ForceVersion);
            if (run == null)
            {
                session.Log($"vnr: warning: {Reruns.NoRunIdentity}");
            }
            else if (catalog.FindRun(run) is { } reused)
            {
                return await this.ReuseAsync(leaseId, commit, catalog, reused, cancellationToken).ConfigureAwait(false);
            }

            if (forceVersion == null)
            {
                Reruns.CheckSecondRelease(catalog, commit, run, releases.Naming);
            }

            var releaseBase = catalog.Base;
            this.CheckAnalyzedBase(releaseBase);
            var hotfix = await this.HotfixAsync(catalog, commit, cancellationToken).ConfigureAwait(false);
            if (configuredBase != null && releaseBase != null && forceVersion == null)
            {
                session.Log($"base in {VersioneerConfigReader.FileName} only counts before the first release: the bump applies to the release base {releaseBase.Version.ToNormalizedString()}.");
            }

            var result = this.Next(catalog, releaseBase, hotfix, true, forceVersion);
            var version = result.Version;
            await this.FenceAsync(leaseId, cancellationToken).ConfigureAwait(false);
            var naming = releases.Naming;
            var state = await releases.Store.CheckRemoteAsync(version, cancellationToken).ConfigureAwait(false);
            if (state.HasTag)
            {
                throw new FormatException($"{state.TagRef} exists on {naming.RemoteName} already (VersionExists): {version.ToNormalizedString()} is released, but this clone didn't see it. Re-run the job.");
            }

            if (state.HasMarker)
            {
                throw new FormatException($"{state.MarkerRef} on {naming.RemoteName} is reserved by another run (VersionExists): {version.ToNormalizedString()} is taken, but this clone didn't see it. Re-run the job.");
            }

            var trailers = MarkerTrailers.For(run, releaseBase?.Version.ToNormalizedString(), releaseBase?.Commit, stage.Name, this.BumpName);
            var reserved = await releases.Store.ReserveAsync(version, commit, trailers, cancellationToken).ConfigureAwait(false);
            var markerRef = naming.MarkerRef(version);
            var markerId = reserved switch
            {
                ReserveResult.Created created => created.ObjectId,
                ReserveResult.AlreadyOurs ours => ours.ObjectId,
                ReserveResult.Taken => throw new FormatException($"{markerRef} was reserved by another run (create-only push refused): {version.ToNormalizedString()} is taken. Re-run the job."),
                ReserveResult.Hidden => throw new FormatException($"{naming.RemoteName} hides {naming.MarkerPrefix} from fetch and ls-remote (e.g. uploadpack.hideRefs), so markers can't protect versions; the pushed marker was deleted again. Let the host show {naming.MarkerPrefix}, or set markerPrefix in {VersioneerConfigReader.FileName} to a namespace it shows."),
                ReserveResult.Refused refused => throw new FormatException($"{naming.RemoteName} refused {markerRef} ({refused.Reason}): vnr conclude needs the right to push {naming.MarkerPrefix} (and later refs/tags/) to reserve {version.ToNormalizedString()}."),
                _ => throw new InvalidOperationException($"Unknown reserve result {reserved}."),
            };

            session.Log($"Reserved {version.ToNormalizedString()} as {markerRef} ({ReleaseBase.Short(markerId)}) on {naming.RemoteName}{(reserved is ReserveResult.AlreadyOurs ? ", pushed already by this run" : string.Empty)}.");
            await Leases.ReleaseAsync(session, package, leaseId).ConfigureAwait(false);
            var lineMoved = releaseBase == null || result.Line > scheme.LineOf(releaseBase.Version);
            this.Finish(result.Version, result.Line, true, allocated: true, reused: false, lineMoved, result.Hotfix, markerId, result.Forced ? "forced" : "reserved");
            return 0;
        }

        /// <summary>Numbers a prerelease, without a lease, a push or the server.</summary>
        public async Task<int> PrereleaseAsync(string? commit, string commitSource, CancellationToken cancellationToken)
        {
            if (Builds.OptionValue(options.ForceVersion) is { } forced)
            {
                session.Log($"Version forced to {forced}, but {stage.Name} builds prereleases: the forced version is ignored and a prerelease is numbered.");
            }

            var loaded = await releases.LoadForPrereleaseAsync(commit, options.Offline, cancellationToken).ConfigureAwait(false);
            var found = await Hotfixes.PrereleaseAsync(
                session,
                package,
                releases.History,
                releases.Naming.TagPattern,
                _ => Task.FromResult(loaded),
                _ => Task.FromResult((commit, commitSource)),
                hotfixOption,
                stage.HotfixBranch,
                stage.Name,
                step,
                cancellationToken).ConfigureAwait(false);
            var releaseBase = loaded.Base;
            if (found == null && releaseBase != null)
            {
                session.Log($"Release base: {releaseBase.Version.ToNormalizedString()}, from {releaseBase.RefName}.");
            }
            else if (releaseBase == null && loaded.Catalog.Entries.Count > 0)
            {
                session.Log($"No release tag or pending marker is on the history of {(commit == null ? "the build" : ReleaseBase.Short(commit))}, but {loaded.Catalog.Entries.Count.ToString(CultureInfo.InvariantCulture)} are on other histories: the prerelease numbers from the configured base.");
            }

            var hotfix = found is { Hotfix: true };
            var result = this.Next(loaded.Catalog, releaseBase, hotfix, false, null);
            if (hotfix && !result.Hotfix)
            {
                session.Log($"Not a hotfix preview of {found!.Version}: the build starts a new line{(bump != null ? $" ({bump.Bump} from {bump.Source})" : string.Empty)}, so the prerelease previews it as an ordinary build.");
            }

            this.Finish(result.Version, result.Line, false, allocated: false, reused: false, lineMoved: false, result.Hotfix, null, "prerelease");
            return 0;
        }

        /// <summary>
        /// Refuses a bump that was measured from another commit than the release base it would be applied to. The lease
        /// keeps others from reserving a version since <c>vnr prepare</c>, but a run that freed its lease and then
        /// failed drops its marker at any time: a build analyzed against that marker would release the failed run's
        /// API changes with a bump that doesn't know them.
        /// </summary>
        private void CheckAnalyzedBase(ReleaseRef? releaseBase)
        {
            if (analyzedBase == null || scheme.Kind == SchemeKind.Calendar || string.Equals(analyzedBase, releaseBase?.Commit, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var now = releaseBase == null ? "there is no release base" : $"the release base is {releaseBase.Version.ToNormalizedString()} ({ReleaseBase.Short(releaseBase.Commit ?? string.Empty)})";
            throw new FormatException($"The analysis compared with {ReleaseBase.Short(analyzedBase)}, but {now} (ReleaseBaseChanged): another run dropped or changed its version since vnr prepare, so the bump doesn't count from this base. Re-run the job.");
        }

        /// <summary>Outputs the version an earlier attempt of the run reserved: nothing is pushed.</summary>
        private async Task<int> ReuseAsync(Guid leaseId, string commit, ReleaseCatalog catalog, ReleaseRef reused, CancellationToken cancellationToken)
        {
            Reruns.CheckCommit(reused, commit, run!);
            var before = LocalReleases.Without(catalog, reused);
            var hotfix = await this.HotfixAsync(before, commit, cancellationToken).ConfigureAwait(false);
            session.Log($"Re-run of {run!.Run}: {reused.Version.ToNormalizedString()} ({Reruns.Describe(reused)}) already belongs to this run; nothing is reserved.");
            await Leases.ReleaseAsync(session, package, leaseId).ConfigureAwait(false);

            // The tag and the marker hold the version without metadata: the metadata, line and scheme are computed again.
            var input = new VersionInput(VersioningMode.NoChange, reused.Version, true, stage.Name, null, null, null, stage.Metadata, stage.MetadataFormat, options.Parameter);
            var version = VersioningErrors.Run(() => VersionCalculator.Calculate(input, [], session.Context.Now()));
            var line = scheme.LineOf(reused.Version);
            var lineMoved = before.Base == null || line > scheme.LineOf(before.Base.Version);

            // No {MarkerId}: the marker is the earlier attempt's, and vnr complete --publish-outcome skipped with it
            // would delete it, maybe after that attempt published part of the version.
            this.Finish(version, line, true, allocated: false, reused: true, lineMoved, hotfix, null, "reused by this run");
            return 0;
        }

        /// <summary>Decides whether a stable build is a hotfix: <c>--hotfix</c> (vnr prepare's <c>{Hotfix}</c>), else as the stage says (choice C8).</summary>
        private async Task<bool> HotfixAsync(ReleaseCatalog catalog, string commit, CancellationToken cancellationToken)
        {
            var decided = Hotfixes.Decide(hotfixOption, stage.HotfixBranch, stage.Name, session);
            if (decided is { } chosen)
            {
                if (hotfixOption is HotfixOption.True or HotfixOption.False)
                {
                    session.Log(chosen
                        ? $"--hotfix true: a hotfix of {catalog.Base?.Version.ToNormalizedString() ?? "(no release base)"}, without looking for releases on other histories."
                        : $"--hotfix false: an ordinary build from {catalog.Base?.Version.ToNormalizedString() ?? "(no release base)"}, without looking for releases on other histories.");
                }

                return chosen;
            }

            var found = await ReleaseBase.FromCatalogAsync(session, releases.History, catalog, catalog.Base, releases.Naming.TagPattern, commit, step, false, cancellationToken).ConfigureAwait(false);
            return found.Hotfix;
        }

        private ReleaseNumberingResult Next(ReleaseCatalog catalog, ReleaseRef? releaseBase, bool hotfix, bool isStable, string? forceVersion) =>
            VersioningErrors.Run(() => ReleaseNumbering.Next(new ReleaseNumberingInput(
                package,
                scheme,
                step,
                catalog.Taken,
                releaseBase?.Version,
                hotfix,
                this.Bump,
                configuredBase,
                isStable,
                stage.Name,
                stage.PrereleaseFormat,
                stage.Prefix,
                stage.Postfix,
                stage.Metadata,
                stage.MetadataFormat,
                options.Parameter,
                forceVersion,
                session.Context.Now(),
                ecosystem)));

        /// <summary>
        /// Renews the lease right before the push (the fence): a lease that ended, or that ends within
        /// <see cref="FenceMargin"/>, stops the reservation, since another run may number from refs without this one's.
        /// </summary>
        private async Task FenceAsync(Guid leaseId, CancellationToken cancellationToken)
        {
            LeaseResponse renewed;
            try
            {
                renewed = await session.RequireClient.RenewLeaseAsync(package, leaseId, true, cancellationToken).ConfigureAwait(false);
            }
            catch (VersioneerApiException exception) when (exception.Status is 404 or 410)
            {
                throw new FormatException($"The lease {leaseId} ended ({exception.Message}) before the version was reserved: another run may have numbered from refs without this run's; re-run the job.", exception);
            }

            var expires = AsUtc(renewed.ExpiresAt);
            var ends = renewed.HoldUntil is { } holdUntil && AsUtc(holdUntil) < expires ? AsUtc(holdUntil) : expires;
            if (renewed.IsEnded || ends < DateTime.UtcNow + FenceMargin)
            {
                var reason = renewed.IsEnded ? renewed.EndReason ?? "ended" : $"it ends at {ends.ToString("u", CultureInfo.InvariantCulture)}, less than {FenceMargin.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s from now";
                throw new FormatException($"The lease {leaseId} ended ({reason}) before the version was reserved: another run may have numbered from refs without this run's; re-run the job.");
            }
        }

        private void Finish(NuGetVersion version, Line line, bool isStable, bool allocated, bool reused, bool lineMoved, bool hotfix, string? markerId, string kind)
        {
            var details = new List<string> { stage.Name, $"line {line}", scheme.Name, kind };
            if (hotfix)
            {
                details.Add(isStable ? "a hotfix of the release base" : "a hotfix preview of the release base");
            }

            session.Log($"{package} {version.ToFullString()} ({string.Join(", ", details)})");
            var (ecosystemName, name) = VersioneerClient.ParsePackage(package);
            var output = new VersionOutput(
                ecosystemName,
                name,
                version.ToNormalizedString(),
                version.ToFullString(),
                stage.Name,
                isStable,
                line.ToString(),
                scheme.Name,
                this.BumpName,
                allocated,
                reused,
                lineMoved,
                hotfix,
                markerId);
            Builds.Finish(session, options.Write, options.OutputFormats, options.OutputFile, output);
        }
    }
}
