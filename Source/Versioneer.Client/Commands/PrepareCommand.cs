// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PrepareCommand.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.Api;
using Versioneer.Client.Configuration;
using Versioneer.Client.Output;
using Versioneer.Client.ReleaseStore;
using Versioneer.Client.Runs;
using Versioneer.Domain.Versioning;

/// <summary>
/// <c>vnr prepare</c> (ADR 0022, ADR 0024): before the version analysis of a stable build, takes the package's lease,
/// waits in line until it holds it, then fetches the release tags and pending markers and finds the release base (the
/// highest of them on HEAD's history) while it holds it, and starts the lease keeper. A re-run of a run that reserved a
/// version already gets it as <c>ReusedVersion</c>; a commit released already (or reserved by another run) is refused
/// unless <c>--force-version</c> is given. With a patch step above 1 it also tells whether the build is a hotfix of the
/// base (ADR 0023); it looks for a hotfix on the stage's hotfix branches only, unless <c>--hotfix</c> says otherwise. A
/// prerelease build (and the built-in stage <c>none</c>) needs no lease: the lease is <c>none</c>, and the base comes from
/// one <c>ls-remote</c> merged with the local refs, or the local refs only with <c>--offline</c>.
/// </summary>
internal static class PrepareCommand
{
    /// <summary>How long a stable build in CI waits for a server that is asleep, and for its database.</summary>
    internal static readonly TimeSpan WakeUpPatience = TimeSpan.FromMinutes(4);

    private static readonly Regex Duration = new(@"^\s*(?<Value>\d+(?:\.\d+)?)\s*(?<Unit>ms|s|m|h)?\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>Runs the command.</summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    /// <exception cref="FormatException">An option is invalid, or the clone can't show the release base.</exception>
    public static async Task<int> RunAsync(CommandContext context, PrepareOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        var hold = ParseDuration(Builds.OptionValue(options.LeaseTime)) ?? Leases.DefaultHold;
        var hotfix = Hotfixes.Parse(options.Hotfix);
        var source = await StageResolver.ReadAsync(context, options.StageFile, options.Stage, options.Ref, cancellationToken).ConfigureAwait(false);
        var ci = CiRun.Detect(context.Environment);
        var run = RunIdentity.Resolve(ci, options.Run, options.RunAttempt);
        using var session = Session.Create(context, options.Server);
        var stage = StageResolver.Resolve(session, source, null);
        var package = options.Package ?? session.Config.Package;
        var releases = LocalReleases.Create(session, options.TagPattern, options.Remote);
        if (!stage.IsStable)
        {
            session.Log(StageResolver.IsBuiltInNone(session.Config, stage)
                ? $"Stage: {StageMatcher.NoneStage} (built-in), which builds prereleases and needs no lease: lease {Leases.None}."
                : $"Stage {stage.Name} builds prereleases, which need no lease: lease {Leases.None}.");
            var (built, builtSource) = await Builds.CommitWithSourceAsync(session, options.Commit, cancellationToken).ConfigureAwait(false);
            var loaded = await releases.LoadForPrereleaseAsync(built, options.Offline, cancellationToken).ConfigureAwait(false);
            var step = package == null ? PatchSteps.For(null, session.Config.PatchStep) : LocalReleases.Scheme(session.Config, null, package).PatchStep;
            var preview = await Hotfixes.PrereleaseAsync(
                session,
                package ?? "the package",
                releases.History,
                releases.Naming.TagPattern,
                _ => Task.FromResult(loaded),
                _ => Task.FromResult((built, builtSource)),
                hotfix,
                stage.HotfixBranch,
                stage.Name,
                step,
                cancellationToken).ConfigureAwait(false);
            var found = preview ?? BaseOf(session, loaded, releases.Naming.TagPattern, built);
            Write(session, options, Leases.None, found, null, stage.Name, false, package);
            return 0;
        }

        package = session.Package(options.Package);
        var (_, _, patchStep) = LocalReleases.Scheme(session.Config, null, package);
        var directory = context.WorkingDirectory;
        await ReleaseBase.RequireHistoryAsync(releases.History, directory, cancellationToken).ConfigureAwait(false);
        var (commit, commitSource) = await Builds.CommitWithSourceAsync(session, options.Commit, cancellationToken).ConfigureAwait(false);
        if (commit == null || await releases.History.ResolveRevisionAsync(commit, cancellationToken).ConfigureAwait(false) == null)
        {
            throw new FormatException($"The commit{(commit == null ? string.Empty : $" {commit}")} ({commitSource}) isn't in this repository, so its release base can't be found.");
        }

        session.Log($"Stage {stage.Name} builds a stable version of {package} from {ReleaseBase.Short(commit)} ({commitSource}): taking the package's lease.");
        if (session.Run != null)
        {
            // Only in CI: at a terminal, a wrong address should show at once.
            await session.RequireClient.WaitUntilAwakeAsync(WakeUpPatience, session.Log, cancellationToken).ConfigureAwait(false);
        }

        var lease = await Leases.TakeAsync(session, package, stage.Name, commit, hold, cancellationToken).ConfigureAwait(false);
        try
        {
            var loaded = await releases.LoadForStableAsync(commit, cancellationToken).ConfigureAwait(false);
            var catalog = loaded.Catalog;
            ReleaseRef? reused = null;
            if (run == null)
            {
                session.Log($"vnr: warning: {Reruns.NoRunIdentity}");
            }
            else if (catalog.FindRun(run) is { } previous)
            {
                Reruns.CheckCommit(previous, commit, run);
                reused = previous;
                catalog = LocalReleases.Without(catalog, previous);
                session.Log($"Re-run of {run.Run}: {previous.Version.ToNormalizedString()} ({Reruns.Describe(previous)}) already belongs to this run, and vnr conclude reuses it.");
            }

            if (reused == null && Builds.OptionValue(options.ForceVersion) == null)
            {
                Reruns.CheckSecondRelease(catalog, commit, run, releases.Naming);
            }

            var decided = Hotfixes.Decide(hotfix, stage.HotfixBranch, stage.Name, session);
            var found = await ReleaseBase.FromCatalogAsync(session, releases.History, catalog, catalog.Base, releases.Naming.TagPattern, commit, decided == null ? patchStep : PatchSteps.Default, false, cancellationToken).ConfigureAwait(false);
            if (decided is { } chosen)
            {
                // Fail before the build instead of in vnr conclude.
                if (chosen && patchStep <= PatchSteps.Default)
                {
                    throw new FormatException($"--hotfix true, but {package} counts its patches in steps of 1, which leaves no room for a hotfix (HotfixNotAllowed). Leave --hotfix blank, or set patchStep in {VersioneerConfigReader.FileName} to 10 or 100.");
                }

                if (chosen && found.Version == null)
                {
                    throw new FormatException($"--hotfix true, but no release of {package} is on the history of {ReleaseBase.Short(commit)}: there is no release base to make a hotfix of (HotfixNotAllowed).");
                }

                found = found with { Hotfix = chosen };
                if (hotfix is HotfixOption.True or HotfixOption.False)
                {
                    session.Log(chosen
                        ? $"--hotfix true: a hotfix of {found.Version ?? "(no release base)"}, without looking for releases on other histories."
                        : $"--hotfix false: an ordinary build from {found.Version ?? "(no release base)"}, without looking for releases on other histories.");
                }
            }
            else if (patchStep <= PatchSteps.Default)
            {
                session.Log($"{package} counts its patches in steps of 1, which leaves no room for hotfixes: an ordinary build.");
            }

            await LeaseKeeper.StartAsync(session, options.Server, package, lease, cancellationToken).ConfigureAwait(false);
            Write(session, options, lease.Id.ToString("D", CultureInfo.InvariantCulture), found, reused?.Version.ToNormalizedString(), stage.Name, true, package);
            return 0;
        }
        catch
        {
            await Leases.ReleaseAsync(session, package, lease.Id).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Parses a duration: a number with <c>ms</c>, <c>s</c>, <c>m</c> (the default) or <c>h</c>, or <c>hh:mm:ss</c>.</summary>
    /// <param name="value">The value, or <c>null</c>.</param>
    /// <returns>The duration, or <c>null</c> when there is none.</returns>
    /// <exception cref="FormatException">It isn't a positive duration.</exception>
    internal static TimeSpan? ParseDuration(string? value)
    {
        if (value == null)
        {
            return null;
        }

        TimeSpan duration;
        if (Duration.Match(value) is { Success: true } match)
        {
            var number = double.Parse(match.Groups["Value"].Value, CultureInfo.InvariantCulture);
            duration = match.Groups["Unit"].Value.ToLowerInvariant() switch
            {
                "ms" => TimeSpan.FromMilliseconds(number),
                "s" => TimeSpan.FromSeconds(number),
                "h" => TimeSpan.FromHours(number),
                _ => TimeSpan.FromMinutes(number),
            };
        }
        else if (!TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out duration))
        {
            throw new FormatException($"--lease-time '{value}' isn't a duration, e.g. 15m, 900s or 1h.");
        }

        return duration > TimeSpan.Zero ? duration : throw new FormatException($"--lease-time '{value}' must be longer than 0.");
    }

    private static ReleaseBase.Found BaseOf(Session session, LoadedReleases loaded, string tagPattern, string? commit)
    {
        if (loaded.Base is not { } releaseBase)
        {
            session.Log($"No release yet: no release tag or pending marker matching {tagPattern} is on the history{(commit == null ? string.Empty : $" of {ReleaseBase.Short(commit)}")}.");
            return new ReleaseBase.Found(null, null, null);
        }

        var version = releaseBase.Version.ToNormalizedString();
        session.Log($"Release base: {version} (commit {ReleaseBase.Short(releaseBase.Commit ?? string.Empty)}), from {releaseBase.RefName}.");
        return new ReleaseBase.Found(version, releaseBase.Commit, ReleaseBase.SourceOf(releaseBase));
    }

    private static void Write(Session session, PrepareOptions options, string lease, ReleaseBase.Found? found, string? reusedVersion, string stage, bool isStable, string? package)
    {
        var (ecosystem, name) = package == null ? (string.Empty, string.Empty) : VersioneerClient.ParsePackage(package);
        if (options.OutputFormats is { Count: > 0 } formats)
        {
            object?[] values =
            [
                lease,
                found?.Version ?? string.Empty,
                found?.Commit ?? string.Empty,
                found?.Source ?? string.Empty,
                found?.Since ?? string.Empty,
                reusedVersion ?? string.Empty,
                found?.Hotfix == true ? "true" : "false",
                stage,
                isStable,
                package ?? string.Empty,
                name,
                ecosystem,
                "\"",
                Environment.NewLine,
            ];
            OutputFormats.Write(formats, options.OutputFile == null ? null : session.Context.FullPath(options.OutputFile), OutputFormats.PrepareNames, values, session.Context.Out);
        }
        else
        {
            session.Context.Out.WriteLine(lease);
        }
    }
}

/// <summary>The options of <c>vnr prepare</c>.</summary>
/// <param name="Server">The server options.</param>
/// <param name="StageFile">The stage file <c>spt stage</c> wrote; excludes <paramref name="Stage"/> and <paramref name="Ref"/>.</param>
/// <param name="Package">The package.</param>
/// <param name="LeaseTime">How long to hold the lease once acquired, e.g. <c>15m</c>; the server caps it.</param>
/// <param name="Commit">The commit that is built; git's <c>HEAD</c> by default.</param>
/// <param name="TagPattern">The release tags, a prefix followed by <c>*</c>: <c>tagPattern</c> in <c>versioneer.yml</c>, else <c>v.*</c>, by default.</param>
/// <param name="OutputFormats">spt-style output formats with <see cref="OutputFormats.PrepareNames"/>.</param>
/// <param name="OutputFile">The file for <c>&gt;|format</c>.</param>
/// <param name="Hotfix">
/// Blank (or <c>null</c>) looks for a hotfix on the stage's hotfix branches only; <c>auto</c> looks on any branch;
/// <c>true</c> or <c>false</c> decides without looking (ADR 0023).
/// </param>
/// <param name="Remote">The remote of the release tags and markers: <c>remote</c> in <c>versioneer.yml</c>, else <c>origin</c>, by default.</param>
/// <param name="Run">The run, <c>&lt;host&gt;/&lt;repository&gt;/&lt;run id&gt;</c>; the CI system's by default.</param>
/// <param name="RunAttempt">The run's attempt; the CI system's by default.</param>
/// <param name="Offline">Whether a prerelease reads the local refs only, without <c>ls-remote</c>.</param>
/// <param name="ForceVersion">A forced version: a commit released already isn't refused (choice C10).</param>
/// <param name="Stage">A stage name: a configured stage, or a stage of its own (stable); the ref is matched without it.</param>
/// <param name="Ref">The git ref the stages are matched against: the CI system's, else git's, by default.</param>
internal sealed record PrepareOptions(
    ServerOptions Server,
    string? StageFile,
    string? Package = null,
    string? LeaseTime = null,
    string? Commit = null,
    string? TagPattern = null,
    IReadOnlyList<string>? OutputFormats = null,
    string? OutputFile = null,
    string? Hotfix = null,
    string? Remote = null,
    string? Run = null,
    string? RunAttempt = null,
    bool Offline = false,
    string? ForceVersion = null,
    string? Stage = null,
    string? Ref = null);
