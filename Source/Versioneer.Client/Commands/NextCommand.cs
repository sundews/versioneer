// --------------------------------------------------------------------------------------------------------------------
// <copyright file="NextCommand.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Versioneer.Client.Api;
using Versioneer.Client.Configuration;
using Versioneer.Client.Manifests;
using Versioneer.Client.Output;
using Versioneer.Client.Runs;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Versioning;

/// <summary>
/// <c>vnr next</c>: matches the stage, detects a bump, asks the server for the next version, then writes it into
/// manifests and outputs. Prints the full version when no output format is given. Without a scheme, a package that has
/// none yet gets <c>three-part</c>, vnr's default (plan §10.1). With <c>--stage-file</c>, the stage comes from the file
/// <c>spt stage</c> wrote instead of matching the ref (ADR 0019). With <c>--force-version</c> on a stable stage, the
/// version is recorded like <c>vnr record</c> does instead of allocated, and the run fails if it is taken (ADR 0020).
/// A stable version is allocated under the package's lease (ADR 0022): <c>vnr conclude</c> uses the lease
/// <c>vnr prepare</c> took, whose release base the bump applies to; <c>vnr next</c> with a CI job's OIDC token takes the
/// lease itself (planned from the current line); other credentials wait while another run holds it. A prerelease on a
/// hotfix branch looks for a hotfix of its release base without a lease, and previews it (ADR 0023).
/// </summary>
internal static class NextCommand
{
    /// <summary>Runs <c>vnr next</c>.</summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    public static Task<int> RunAsync(CommandContext context, NextOptions options, CancellationToken cancellationToken) =>
        RunAsync(context, options, null, cancellationToken);

    /// <summary>Runs <c>vnr next</c>, or the allocation of <c>vnr conclude</c> (ADR 0022).</summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="conclusion">For <c>vnr conclude</c>: the lease of <c>vnr prepare</c>; <c>null</c> for <c>vnr next</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    internal static async Task<int> RunAsync(CommandContext context, NextOptions options, Conclusion? conclusion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        StageFile? stageFile = null;
        if (options.StageFile != null)
        {
            if (string.IsNullOrWhiteSpace(options.StageFile))
            {
                throw new FormatException("--stage-file needs the path of the file spt stage --stage-file wrote.");
            }

            // CI templates expand an unset input to an empty string: a blank --stage or --ref gives no stage or ref.
            options = options with
            {
                Stage = string.IsNullOrWhiteSpace(options.Stage) ? null : options.Stage,
                Ref = string.IsNullOrWhiteSpace(options.Ref) ? null : options.Ref,
            };
            if (options.Stage != null || options.Ref != null)
            {
                throw new FormatException($"--stage-file can't be combined with {(options.Stage != null ? "--stage" : "--ref")}: the stage file already holds the stage spt matched.");
            }

            stageFile = await StageFile.ReadAsync(context.FullPath(options.StageFile), options.StageFile, cancellationToken).ConfigureAwait(false);
        }

        var run = CiRun.Detect(context.Environment);
        var gitRef = options.Ref ?? run?.Ref ?? await Git.CurrentRefAsync(context.WorkingDirectory, cancellationToken).ConfigureAwait(false);
        using var session = Session.Create(context, options.Server, gitRef);
        if (conclusion != null)
        {
            conclusion.HasSession = true;
        }

        try
        {
            return await RunAsync(session, options, stageFile, gitRef, conclusion, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (conclusion?.LeaseId is { } open)
        {
            // vnr conclude: whatever fails before the allocation returned (the stage, git, the bump, Ctrl-C) releases the
            // lease, so the next build in line needn't wait for the keeper's hold time. An allocation the server saved
            // already ended the lease, which stands; a lease released already isn't released again.
            await ReleaseAsync(session, options.Package, open).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Releases a lease, best effort, when the package is known; a lease released already in this session isn't
    /// released again.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="package">The <c>--package</c> option.</param>
    /// <param name="id">The lease's ID.</param>
    /// <returns>A task.</returns>
    internal static async Task ReleaseAsync(Session session, string? package, Guid id)
    {
        string resolved;
        try
        {
            resolved = session.Package(package);
        }
        catch (FormatException exception)
        {
            session.Log($"vnr: warning: couldn't release the lease {id}: {exception.Message}");
            return;
        }

        await Leases.ReleaseAsync(session, resolved, id).ConfigureAwait(false);
    }

    /// <summary>Writes manifests and outputs; prints the full version when there are no output formats.</summary>
    /// <param name="session">The session.</param>
    /// <param name="write">The <c>--write</c> option.</param>
    /// <param name="outputFormats">The output formats.</param>
    /// <param name="outputFile">The output file.</param>
    /// <param name="output">The version.</param>
    internal static void Finish(Session session, IReadOnlyList<string>? write, IReadOnlyList<string>? outputFormats, string? outputFile, VersionOutput output)
    {
        var manifests = write is { Count: > 0 }
            ? write.Select(session.Context.FullPath)
            : session.Config.Write.Select(session.ConfigRelative);
        foreach (var manifest in manifests)
        {
            Manifests.WriteVersion(manifest, output.FullVersion);
            session.Log($"Wrote {output.FullVersion} to {Path.GetRelativePath(session.Context.WorkingDirectory, manifest)}.");
        }

        if (outputFormats is { Count: > 0 })
        {
            OutputFormats.Write(outputFormats, outputFile == null ? null : session.Context.FullPath(outputFile), output, session.Context.Out);
        }
        else
        {
            session.Context.Out.WriteLine(output.FullVersion);
        }
    }

    /// <summary>The run identity sent in the body when there is no token (Development servers only).</summary>
    /// <param name="session">The session.</param>
    /// <returns>The run identity, or <c>null</c>.</returns>
    internal static string? AnonymousRunIdentity(Session session) =>
        session.Credentials.IsAnonymous && session.Run?.RunId is { } runId ? $"{session.Run.Provider}/{runId}" : null;

    /// <summary>
    /// Reads an option CI may pass blank: an unset output expands to an empty string, and <c>""</c> or <c>''</c> are blank
    /// too.
    /// </summary>
    /// <param name="value">The option.</param>
    /// <returns>The trimmed value, or <c>null</c> when it is blank.</returns>
    internal static string? OptionValue(string? value) =>
        value?.Trim().Trim('"', '\'').Trim() is { Length: > 0 } trimmed ? trimmed : null;

    /// <summary>
    /// Gets the commit a version is built from (ADR 0021): <c>--commit</c> (a full commit name, or a revision git
    /// resolves), else git's <c>HEAD</c>, the commit that is built, else the CI's commit outside a repository; none
    /// otherwise. Warns when the CI's commit isn't <c>HEAD</c> (a job that checked out another ref).
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="option">The <c>--commit</c> option.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The commit in lower case, or <c>null</c>.</returns>
    /// <exception cref="FormatException"><c>--commit</c> names no commit.</exception>
    internal static async Task<string?> CommitAsync(Session session, string? option, CancellationToken cancellationToken) =>
        (await CommitWithSourceAsync(session, option, cancellationToken).ConfigureAwait(false)).Commit;

    /// <summary>Gets the commit a version is built from, as <see cref="CommitAsync"/> does, and where it came from.</summary>
    /// <param name="session">The session.</param>
    /// <param name="option">The <c>--commit</c> option.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The commit in lower case, or <c>null</c>, and its source for messages.</returns>
    /// <exception cref="FormatException"><c>--commit</c> names no commit.</exception>
    internal static async Task<(string? Commit, string Source)> CommitWithSourceAsync(Session session, string? option, CancellationToken cancellationToken)
    {
        var directory = session.Context.WorkingDirectory;
        if (OptionValue(option) is { } value)
        {
            var commit = CommitSha.TryNormalize(value, out var normalized)
                ? normalized
                : await Git.ResolveCommitAsync(directory, value, cancellationToken).ConfigureAwait(false)
                    ?? throw new FormatException($"--commit '{value}' isn't a commit: give its full name (40 or 64 hex digits), or a revision of the repository vnr runs in.");
            return (commit, "--commit");
        }

        string? fromCi = null;
        if (session.Run?.Commit is { } ciCommit)
        {
            if (CommitSha.TryNormalize(ciCommit, out var normalized))
            {
                fromCi = normalized;
            }
            else
            {
                session.Log($"vnr: warning: the CI's commit '{ciCommit}' isn't a full commit name; it is ignored.");
            }
        }

        if (await Git.ResolveCommitAsync(directory, "HEAD", cancellationToken).ConfigureAwait(false) is { } head)
        {
            if (fromCi != null && fromCi != head)
            {
                session.Log($"vnr: warning: the CI's commit {ReleaseBase.Short(fromCi)} isn't HEAD {ReleaseBase.Short(head)}, which is checked out and built here; vnr uses HEAD. A server that checks the commit against the CI's OIDC token refuses it (CommitMismatch).");
            }

            return (head, "git's HEAD");
        }

        return fromCi != null ? (fromCi, $"the CI ({session.Run!.Provider})") : (null, "none");
    }

    /// <summary>
    /// The stage from spt's stage file: the configured stage named like the file's version stage, else its stage, with
    /// the file's prefix and postfix where the stage sets none; its regex isn't used. Without one, a stage of its own,
    /// stable as spt decided; a prerelease then needs <c>--prerelease-format</c>.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="options">The options.</param>
    /// <param name="file">The stage file.</param>
    /// <returns>The stage.</returns>
    /// <exception cref="FormatException">The stage can't be built.</exception>
    internal static StageMatch Stage(Session session, NextOptions options, StageFile file)
    {
        var stages = session.Config.Stages;
        var configured = (string.IsNullOrEmpty(file.VersionStage) ? null : stages.FirstOrDefault(x => x.Name == file.VersionStage))
            ?? (string.IsNullOrEmpty(file.Stage) ? null : stages.FirstOrDefault(x => x.Name == file.Stage));
        if (configured != null)
        {
            var stage = StageMatcher.Create(configured, file.Prefix, file.Postfix, file.HotfixBranch);
            session.Log($"Stage: {stage.Name}, from the stage file and {VersioneerConfigReader.FileName}.");
            if (file.IsStable is { } isStable && isStable != stage.IsStable)
            {
                session.Log($"spt selected {Describe(file)} as {(isStable ? "a stable stage" : "a prerelease stage")}, but {stage.Name} in {VersioneerConfigReader.FileName} is {(stage.IsStable ? "stable" : "a prerelease")}; {VersioneerConfigReader.FileName} wins.");
            }

            return stage;
        }

        // --prerelease-format makes the stage a prerelease anyway (Overridden), so isStable only matters without it.
        if (options.PrereleaseFormat == null)
        {
            var names = string.Join(" or ", new[] { file.VersionStage, file.Stage }.Where(x => !string.IsNullOrEmpty(x)).Distinct(StringComparer.Ordinal).Select(x => $"'{x}'"));
            if (file.IsStable == null)
            {
                throw new FormatException($"The stage file '{options.StageFile}' has no isStable, and {VersioneerConfigReader.FileName} has no stage named {names}.");
            }

            if (file.IsStable == false)
            {
                throw new FormatException($"The stage '{file.Name}' from the stage file builds a prerelease, but {VersioneerConfigReader.FileName} has no stage named {names} to take its prerelease format from. Add the stage with a prerelease format to {VersioneerConfigReader.FileName}, or use --prerelease-format.");
            }
        }

        session.Log($"Stage: {file.Name}, from the stage file ({(options.PrereleaseFormat != null ? "a prerelease, from --prerelease-format" : "stable")}; not in {VersioneerConfigReader.FileName}).");
        return new StageMatch(file.Name, options.PrereleaseFormat == null, null, StageMatcher.Sanitize(file.Prefix), StageMatcher.Sanitize(file.Postfix), null, null, file.HotfixBranch);
    }

    /// <summary>Runs <c>vnr next</c> or the allocation of <c>vnr conclude</c> in its session.</summary>
    private static async Task<int> RunAsync(Session session, NextOptions options, StageFile? stageFile, string? gitRef, Conclusion? conclusion, CancellationToken cancellationToken)
    {
        var context = session.Context;
        var config = session.Config;
        var hotfixOption = Hotfixes.Parse(options.Hotfix);
        var package = session.Package(options.Package);
        var schemeName = options.Scheme ?? config.Scheme;
        VersioningScheme? scheme = null;
        if (schemeName != null && !VersioningScheme.TryParse(schemeName, out scheme, out var schemeError))
        {
            throw new FormatException(schemeError);
        }

        var stage = Overridden(stageFile != null ? Stage(session, options, stageFile) : Stage(config, options, gitRef), options);
        var commit = await CommitAsync(session, options.Commit, cancellationToken).ConfigureAwait(false);

        // vnr conclude: a stable stage allocates with the lease of vnr prepare; a prerelease needs none (ADR 0022).
        Guid? leaseId = null;
        if (conclusion != null)
        {
            if (conclusion.LeaseId is { } id && stage.IsStable)
            {
                leaseId = id;
            }
            else if (conclusion.LeaseId is { } unneeded)
            {
                session.Log($"vnr: warning: {stage.Name} builds prereleases, which need no lease; releasing the lease {unneeded}.");
                await Leases.ReleaseAsync(session, package, unneeded).ConfigureAwait(false);
            }
            else if (stage.IsStable)
            {
                throw new FormatException($"{stage.Name} builds stable versions, which are allocated under the lease vnr prepare takes, but --lease is '{Leases.None}'. Run vnr prepare with the same stage file, and pass its lease.");
            }
        }

        // A forced version (SPP_FORCE_VERSION_IF_SET) is recorded like vnr record does, and fails if the version is taken.
        // CI passes the secret to every run, so only a stable stage records it; a prerelease stage allocates as usual.
        var forceVersion = OptionValue(options.ForceVersion);
        if (forceVersion != null)
        {
            if (stage.IsStable)
            {
                return await RecordForcedAsync(session, options, stage, package, schemeName, forceVersion, commit, leaseId, cancellationToken).ConfigureAwait(false);
            }

            session.Log($"Version forced to {forceVersion}, but {stage.Name} builds prereleases: the forced version is ignored and a prerelease is allocated.");
        }

        // A prerelease takes no lease, so it looks for a hotfix itself, as vnr prepare does for a stable build (ADR 0023);
        // a stable build's hotfix is on the lease vnr prepare took.
        ReleaseBase.Found? hotfixBase = null;
        if (!stage.IsStable)
        {
            var found = await Hotfixes.PrereleaseAsync(
                session,
                package,
                _ => Task.FromResult((commit, commit == null ? "none" : "the commit that is built")),
                hotfixOption,
                stage.HotfixBranch,
                stage.Name,
                OptionValue(options.TagPattern),
                cancellationToken).ConfigureAwait(false);
            hotfixBase = found is { Hotfix: true } ? found : null;
        }
        else if (hotfixOption != HotfixOption.Stage)
        {
            session.Log($"vnr: warning: --hotfix is ignored: {stage.Name} builds stable versions, whose hotfix vnr prepare decides and stores on the lease.");
        }

        if (leaseId != null && config.Base != null)
        {
            session.Log($"base in {VersioneerConfigReader.FileName} only counts before the first release: with a lease, the bump applies to the release base vnr prepare found.");
        }

        var baseVersion = scheme?.Kind == SchemeKind.Calendar ? null : await BaseAsync(session, options).ConfigureAwait(false);
        var commitMessage = await CommitMessageAsync(session, options, config.Bump, cancellationToken).ConfigureAwait(false);
        var bump = BumpDetector.Detect(options.Bump, config.Bump, context.Environment, commitMessage);

        // vnr conclude passes the analysis' bump to every stage (ADR 0022). Without a lease to apply it to (a prerelease
        // stage), patch on three-part is none: a prerelease never moves the line. Without a configured scheme, the
        // server's answer decides. With a lease, the server applies it to the release base, where patch is the next patch.
        var isPatch = bump != null && bump.Bump.Equals("patch", StringComparison.OrdinalIgnoreCase);
        var patchMayBeNone = conclusion != null && leaseId == null && isPatch;
        if (patchMayBeNone && scheme?.Kind == SchemeKind.ThreePart)
        {
            session.Log($"Bump: patch from {bump!.Source} is none on {scheme.Name}: {stage.Name} builds prereleases, which never move the line.");
            bump = null;
        }

        // With the lease of vnr prepare, a line that follows the date ignores the analysis' bump, as the server does.
        if (bump != null && leaseId != null && scheme?.Kind == SchemeKind.Calendar)
        {
            session.Log($"Bump: {bump.Bump} from {bump.Source} is ignored on {scheme.Name}: the line follows the date.");
            bump = null;
        }

        if (bump != null && scheme != null && !scheme.Bumps.Any(x => x.ToString().Equals(bump.Bump, StringComparison.OrdinalIgnoreCase))
            && !(leaseId != null && scheme.Kind == SchemeKind.ThreePart && isPatch))
        {
            throw new FormatException(scheme.Kind == SchemeKind.Calendar
                ? $"{package} uses {scheme.Name}, which has no bumps: the line moves with the date. The bump came from {bump.Source}."
                : $"{package} uses {scheme.Name}, which bumps {string.Join(", ", scheme.Bumps).ToLowerInvariant()}, not {bump.Bump}. The bump came from {bump.Source}.");
        }

        if (bump != null)
        {
            session.Log($"Bump: {bump.Bump}, from {bump.Source}.");
        }

        var body = new NextVersionBody(
            schemeName,
            baseVersion,
            bump?.Bump,
            stage.Name,
            stage.IsStable,
            stage.PrereleaseFormat,
            stage.Prefix,
            stage.Postfix,
            stage.Metadata,
            stage.MetadataFormat,
            options.Parameter,
            AnonymousRunIdentity(session),
            commit,
            HotfixBase: hotfixBase?.Version,
            HotfixBaseCommit: hotfixBase?.Commit);
        NextVersionResponse result;
        if (leaseId is { } held)
        {
            result = await WithLeaseAsync(session, package, held, () => NextAsync(session, package, body with { Lease = held.ToString("D") }, schemeName, cancellationToken)).ConfigureAwait(false);
        }
        else if (conclusion == null && stage.IsStable && session.Credentials.IdToken != null)
        {
            // A CI job's workload identity takes the package's lease itself; without a release base the server plans
            // from the current line, as without a lease.
            var lease = await Leases.TakeAsync(session, package, stage.Name, commit, Leases.DefaultHold, cancellationToken).ConfigureAwait(false);
            result = await WithLeaseAsync(session, package, lease.Id, () => NextAsync(session, package, body with { Lease = lease.Id.ToString("D") }, schemeName, cancellationToken)).ConfigureAwait(false);
        }
        else if (patchMayBeNone && scheme == null)
        {
            try
            {
                result = await NextAsync(session, package, body, schemeName, cancellationToken).ConfigureAwait(false);
            }
            catch (VersioneerApiException exception) when (exception.Code == nameof(VersioningError.OperationNotSupportedForScheme))
            {
                session.Log($"Bump: {package}'s scheme has no patch bump ({exception.Message}); patch from {bump!.Source} is none, since {stage.Name} builds prereleases.");
                bump = null;
                result = await NextAsync(session, package, body with { Bump = null }, schemeName, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (stage.IsStable)
        {
            result = await Leases.RetryWhileHeldAsync(session, package, () => NextAsync(session, package, body, schemeName, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            result = await NextAsync(session, package, body, schemeName, cancellationToken).ConfigureAwait(false);
        }

        if (hotfixBase != null && !result.Hotfix && !(bump is { Bump: var newLine } && !newLine.Equals("patch", StringComparison.OrdinalIgnoreCase)) && hotfixBase.Source == ReleaseBase.TagSource)
        {
            session.Log($"vnr: warning: Not a hotfix preview of {hotfixBase.Version}: {package} has no stable version {hotfixBase.Version} on the server, only the release tag, so the prerelease previews an ordinary build. Import the release tags with their commits (vnr import --from git) to preview hotfixes.");
        }
        else if (hotfixBase != null && !result.Hotfix)
        {
            session.Log($"Not a hotfix preview of {hotfixBase.Version}: the build starts a new line{(bump is { Bump: var asked } && !asked.Equals("patch", StringComparison.OrdinalIgnoreCase) ? $" ({asked} from {bump.Source})" : string.Empty)}, so the prerelease previews it as an ordinary build.");
        }

        session.Log(Describe(package, stage, result));
        var output = new VersionOutput(
            VersioneerClient.ParsePackage(package).Ecosystem,
            VersioneerClient.ParsePackage(package).Name,
            result.Version,
            result.FullVersion,
            stage.Name,
            stage.IsStable,
            result.Line,
            result.Scheme,
            bump?.Bump ?? "none",
            result.Allocated,
            result.Reused,
            result.LineMoved,
            result.Hotfix);
        Finish(session, options.Write, options.OutputFormats, options.OutputFile, output);
        return 0;
    }

    /// <summary>
    /// Records a forced version on a stable stage instead of allocating one, as <c>vnr record</c> does (ADR 0020): no bump,
    /// base or metadata format applies, and a version that exists already fails the run, except for a re-run of the run
    /// that recorded it, which gets it back.
    /// </summary>
    private static async Task<int> RecordForcedAsync(Session session, NextOptions options, StageMatch stage, string package, string? schemeName, string forceVersion, string? commit, Guid? leaseId, CancellationToken cancellationToken)
    {
        var ignored = new[]
            {
                (options.Bump, "--bump"),
                (options.BumpInput, "--bump-input"),
                (options.Base, "--base"),
                (options.MetadataFormat ?? stage.MetadataFormat, "the metadata format"),
                (options.Parameter, "--parameter"),
            }
            .Where(x => !string.IsNullOrWhiteSpace(x.Item1))
            .Select(x => x.Item2)
            .ToList();
        session.Log($"Version forced to {forceVersion} in stage {stage.Name}: recording it instead of allocating one{(ignored.Count > 0 ? $"; {string.Join(", ", ignored)} ignored" : string.Empty)}.");
        var client = session.RequireClient;
        var body = new RecordVersionBody(forceVersion, schemeName, stage.Metadata, stage.Name, AnonymousRunIdentity(session), commit, leaseId?.ToString("D"));
        async Task<NextVersionResponse> RecordAsync()
        {
            try
            {
                return await client.RecordAsync(package, body, cancellationToken).ConfigureAwait(false);
            }
            catch (VersioneerApiException exception) when (exception.Code == nameof(VersioningError.SchemeRequired) && schemeName == null)
            {
                session.Log($"{package} has no scheme yet; setting {VersioningScheme.ThreePartName}. Set scheme in {VersioneerConfigReader.FileName} to choose another.");
                return await client.RecordAsync(package, body with { Scheme = VersioningScheme.ThreePartName }, cancellationToken).ConfigureAwait(false);
            }
        }

        var result = leaseId is { } held
            ? await WithLeaseAsync(session, package, held, RecordAsync).ConfigureAwait(false)
            : await Leases.RetryWhileHeldAsync(session, package, RecordAsync, cancellationToken).ConfigureAwait(false);

        session.Log($"{package} {result.FullVersion} recorded (forced, line {result.Line}, {result.Scheme}{(result.Reused ? ", reused by this run" : string.Empty)}).");
        var (ecosystem, name) = VersioneerClient.ParsePackage(package);
        Finish(
            session,
            options.Write,
            options.OutputFormats,
            options.OutputFile,
            new VersionOutput(ecosystem, name, result.Version, result.FullVersion, stage.Name, true, result.Line, result.Scheme, "none", result.Allocated, result.Reused, result.LineMoved));
        return 0;
    }

    /// <summary>Asks for the next version; a package without a scheme gets three-part when none is configured.</summary>
    private static async Task<NextVersionResponse> NextAsync(Session session, string package, NextVersionBody body, string? schemeName, CancellationToken cancellationToken)
    {
        var client = session.RequireClient;
        try
        {
            return await client.NextAsync(package, body, cancellationToken).ConfigureAwait(false);
        }
        catch (VersioneerApiException exception) when (exception.Code == nameof(VersioningError.SchemeRequired) && schemeName == null)
        {
            session.Log($"{package} has no scheme yet; setting {VersioningScheme.ThreePartName}. Set scheme in {VersioneerConfigReader.FileName} to choose another.");
            return await client.NextAsync(package, body with { Scheme = VersioningScheme.ThreePartName }, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Makes a request with a held lease; when it fails or is cancelled before the server answered, the lease is released
    /// (best effort), so the next run in line needn't wait for it to lapse.
    /// </summary>
    private static async Task<NextVersionResponse> WithLeaseAsync(Session session, string package, Guid leaseId, Func<Task<NextVersionResponse>> request)
    {
        try
        {
            return await request().ConfigureAwait(false);
        }
        catch
        {
            await Leases.ReleaseAsync(session, package, leaseId).ConfigureAwait(false);
            throw;
        }
    }

    private static StageMatch Stage(VersioneerConfig config, NextOptions options, string? gitRef)
    {
        StageMatch stage;
        if (options.Stage != null)
        {
            var configured = config.Stages.FirstOrDefault(x => x.Name == options.Stage);

            // A chosen stage still takes Prefix and Postfix from its regex when the ref matches it.
            stage = configured != null
                ? StageMatcher.Match([configured], gitRef) ?? StageMatcher.Match([configured with { Match = null }], gitRef)!
                : new StageMatch(options.Stage, options.PrereleaseFormat == null, null, null, null, null, null);
        }
        else if (config.Stages.Count == 0)
        {
            throw new FormatException($"No stages: add stages to {VersioneerConfigReader.FileName}, or use --stage.");
        }
        else
        {
            stage = StageMatcher.Match(config.Stages, gitRef)
                ?? throw new FormatException(gitRef == null
                    ? "The git ref is unknown, so no stage matches. Use --ref or --stage."
                    : $"No stage matches '{gitRef}'. Stages: {string.Join(", ", config.Stages.Select(x => x.Name))}. Add a stage without 'match' as a fallback, or use --stage.");
        }

        return stage;
    }

    private static string Describe(StageFile file)
    {
        if (string.IsNullOrEmpty(file.Stage))
        {
            return file.VersionStage!;
        }

        return string.IsNullOrEmpty(file.VersionStage) || file.VersionStage == file.Stage ? file.Stage : $"{file.Stage} ({file.VersionStage})";
    }

    private static StageMatch Overridden(StageMatch stage, NextOptions options) =>
        stage with
        {
            IsStable = options.PrereleaseFormat != null ? false : stage.IsStable,
            PrereleaseFormat = options.PrereleaseFormat ?? stage.PrereleaseFormat,
            Prefix = StageMatcher.Sanitize(options.Prefix) ?? stage.Prefix,
            Postfix = StageMatcher.Sanitize(options.Postfix) ?? stage.Postfix,
            Metadata = options.Metadata ?? stage.Metadata,
            MetadataFormat = options.MetadataFormat ?? stage.MetadataFormat,
        };

    private static Task<string?> BaseAsync(Session session, NextOptions options)
    {
        if (options.Base != null)
        {
            return Task.FromResult<string?>(options.Base);
        }

        var setting = session.Config.Base;
        if (setting?.From is { } from)
        {
            var version = Manifests.ReadVersion(session.ConfigRelative(from))
                ?? throw new FormatException($"{from} has no version to use as the base. Set one, or remove base to use the server's current line.");
            return Task.FromResult<string?>(version);
        }

        return Task.FromResult(setting?.Version);
    }

    private static async Task<string?> CommitMessageAsync(Session session, NextOptions options, BumpConfig? bumpConfig, CancellationToken cancellationToken)
    {
        if (options.BumpInput is { } input)
        {
            var trimmed = input.TrimStart();
            return trimmed.StartsWith('<')
                ? await File.ReadAllTextAsync(session.Context.FullPath(trimmed[1..].Trim()), cancellationToken).ConfigureAwait(false)
                : input;
        }

        if (bumpConfig == null || bumpConfig.CommitMessage.Count == 0)
        {
            return null;
        }

        return session.Run?.CommitMessage ?? await Git.HeadCommitMessageAsync(session.Context.WorkingDirectory, cancellationToken).ConfigureAwait(false);
    }

    private static string Describe(string package, StageMatch stage, NextVersionResponse result)
    {
        var details = new List<string> { stage.Name, $"line {result.Line}", result.Scheme };
        if (result.Reused)
        {
            details.Add("reused by this run");
        }
        else if (result.Allocated)
        {
            details.Add("allocated");
        }
        else
        {
            details.Add("prerelease");
        }

        if (result.Hotfix)
        {
            details.Add("a hotfix of the release base");
        }

        if (result.LineMoved)
        {
            details.Add($"current line now {result.CurrentLine}");
        }

        return $"{package} {result.FullVersion} ({string.Join(", ", details)})";
    }
}

/// <summary>The options of <c>vnr next</c>.</summary>
/// <param name="Server">The server options.</param>
/// <param name="Package">The package.</param>
/// <param name="Scheme">The scheme.</param>
/// <param name="Base">The base version.</param>
/// <param name="Bump">An explicit bump.</param>
/// <param name="BumpInput">The text the bump regexes match, or <c>&lt;file</c>; the commit message by default.</param>
/// <param name="Ref">The git ref the stages are matched against.</param>
/// <param name="Stage">A stage name: a configured stage, or a stage of its own (stable unless a prerelease format is given).</param>
/// <param name="PrereleaseFormat">Overrides the stage's prerelease format.</param>
/// <param name="Prefix">Overrides the prerelease prefix.</param>
/// <param name="Postfix">Overrides the prerelease postfix.</param>
/// <param name="Metadata">Overrides the build metadata.</param>
/// <param name="MetadataFormat">Overrides the metadata format.</param>
/// <param name="Parameter">The value of <c>{Parameter}</c>.</param>
/// <param name="Write">Manifests to write the version into; replaces the configured ones.</param>
/// <param name="OutputFormats">spt-compatible output formats.</param>
/// <param name="OutputFile">The file for <c>&gt;|format</c>.</param>
/// <param name="StageFile">The stage file <c>spt stage</c> wrote; replaces stage matching, so it excludes <paramref name="Stage"/> and <paramref name="Ref"/>.</param>
/// <param name="ForceVersion">A stable version to record instead of allocating one on a stable stage, e.g. SPP_FORCE_VERSION_IF_SET; blank is none, a prerelease stage ignores it.</param>
/// <param name="Commit">The commit the version is built from; git's <c>HEAD</c>, else the CI's commit, by default.</param>
/// <param name="Hotfix">
/// For a prerelease (ADR 0023): blank (or <c>null</c>) looks for a hotfix on the stage's hotfix branches only,
/// <c>auto</c> on any branch, <c>true</c> or <c>false</c> decides without looking. A stable build's hotfix is on the lease.
/// </param>
/// <param name="TagPattern">The release tags' glob when no version with a commit is on the history, <c>v.*</c> by default.</param>
internal sealed record NextOptions(
    ServerOptions Server,
    string? Package = null,
    string? Scheme = null,
    string? Base = null,
    string? Bump = null,
    string? BumpInput = null,
    string? Ref = null,
    string? Stage = null,
    string? PrereleaseFormat = null,
    string? Prefix = null,
    string? Postfix = null,
    string? Metadata = null,
    string? MetadataFormat = null,
    string? Parameter = null,
    IReadOnlyList<string>? Write = null,
    IReadOnlyList<string>? OutputFormats = null,
    string? OutputFile = null,
    string? StageFile = null,
    string? ForceVersion = null,
    string? Commit = null,
    string? Hotfix = null,
    string? TagPattern = null);

/// <summary>What <c>vnr conclude</c> passes to the allocation (ADR 0022).</summary>
/// <param name="LeaseId">The lease of <c>vnr prepare</c>, or <c>null</c> for <c>none</c> (a prerelease).</param>
internal sealed record Conclusion(Guid? LeaseId)
{
    /// <summary>
    /// Gets or sets a value indicating whether the allocation has a session, which releases the lease when anything
    /// fails; before that, <c>vnr conclude</c> releases it itself.
    /// </summary>
    public bool HasSession { get; set; }
}
