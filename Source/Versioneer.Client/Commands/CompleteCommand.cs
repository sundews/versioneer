// --------------------------------------------------------------------------------------------------------------------
// <copyright file="CompleteCommand.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Versioneer.Client.Output;
using Versioneer.Client.ReleaseStore;
using Versioneer.Client.Runs;

/// <summary>
/// <c>vnr complete</c> (ADR 0024): after the publish, turns the pending marker <c>vnr conclude</c> reserved into the
/// release tag (one atomic push where the host supports it, else the tag first and then the marker's delete), deletes
/// this run attempt's own marker when the publish was skipped, and keeps it otherwise, so a re-run reuses the version.
/// Only this build's marker is completed: its object must be <c>--marker</c>, or, without it, its run this run.
/// It needs no server, only the right to push to the remote, and repeating it is harmless. A blank or prerelease
/// version does nothing, so CI can run it after a failed <c>vnr conclude</c> too.
/// </summary>
internal static class CompleteCommand
{
    /// <summary>The result when the marker became the release tag.</summary>
    public const string Completed = "completed";

    /// <summary>The result when the release tag existed already and no marker was left.</summary>
    public const string AlreadyCompleted = "already-completed";

    /// <summary>The result when the marker is kept.</summary>
    public const string Kept = "kept";

    /// <summary>The result when this run attempt's own marker was deleted.</summary>
    public const string Abandoned = "abandoned";

    /// <summary>The result when there was nothing to do.</summary>
    public const string Nothing = "nothing";

    /// <summary>Runs the command.</summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code: 0 also when the marker is kept or there is nothing to do.</returns>
    /// <exception cref="FormatException">An option is invalid, or the release can't be completed.</exception>
    /// <exception cref="ReleaseStoreException">git failed.</exception>
    public static async Task<int> RunAsync(CommandContext context, CompleteOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        var outcome = PublishOutcomes.Parse(options.PublishOutcome, context.Error.WriteLine);
        var text = Builds.OptionValue(options.Version);
        if (text == null)
        {
            context.Error.WriteLine("No version: nothing to complete (vnr conclude gave none, e.g. because the job failed).");
            Write(context, options, string.Empty, outcome, Nothing, string.Empty);
            return 0;
        }

        if (!NuGetVersion.TryParse(text, out var parsed))
        {
            throw new FormatException($"--version '{text}' isn't a version, e.g. 1.3.20: pass vnr conclude's {{Version}}.");
        }

        // The tag and the marker are named without metadata, as vnr conclude reserved the version.
        var version = NuGetVersion.Parse(parsed.ToNormalizedString());
        var normalized = version.ToNormalizedString();
        if (version.IsPrerelease)
        {
            context.Error.WriteLine($"{normalized} is a prerelease: prereleases have no pending marker, so there is nothing to complete.");
            Write(context, options, normalized, outcome, Nothing, string.Empty);
            return 0;
        }

        using var session = Session.Create(context, options.Server);
        var run = RunIdentity.Resolve(session.Run, options.Run, options.RunAttempt);
        var releases = LocalReleases.Create(session, options.TagPattern, options.Remote);
        var naming = releases.Naming;
        var tag = naming.TagName(version);
        var markerRef = naming.MarkerRef(version);
        var marker = Builds.OptionValue(options.Marker);
        string result;
        switch (outcome)
        {
            case PublishOutcome.Success:
                result = await CompleteAsync(session, releases, version, run, marker, cancellationToken).ConfigureAwait(false);
                break;
            case PublishOutcome.Skipped:
                result = await AbandonAsync(session, releases, version, run, marker, cancellationToken).ConfigureAwait(false);
                break;
            default:
                session.Log($"Kept {markerRef}: the publish {Describe(outcome)}, so {normalized} stays reserved; a re-run of this run reuses {normalized}, and vnr complete --publish-outcome success turns it into {tag}.");
                result = Kept;
                break;
        }

        Write(context, options, normalized, outcome, result, tag);
        return 0;
    }

    private static async Task<string> CompleteAsync(Session session, LocalReleases releases, NuGetVersion version, RunIdentity? run, string? marker, CancellationToken cancellationToken)
    {
        var naming = releases.Naming;
        var normalized = version.ToNormalizedString();
        var tag = naming.TagName(version);
        var markerRef = naming.MarkerRef(version);
        var completed = await releases.Store.CompleteAsync(version, run, marker, cancellationToken).ConfigureAwait(false);
        switch (completed)
        {
            case CompleteResult.Completed done:
                session.Log(done.TagCreated
                    ? $"Released {normalized}: created {tag} ({ReleaseBase.Short(done.TagObjectId)}) on {naming.RemoteName} and deleted {markerRef}{(done.Atomic ? " in one atomic push" : ", the tag first, as the remote doesn't support atomic pushes")}."
                    : $"Released {normalized}: {tag} was on {naming.RemoteName} already (an earlier vnr complete was interrupted), and {markerRef} is deleted.");
                if (done.Warning != null)
                {
                    session.Log($"vnr: warning: {done.Warning}");
                }

                return Completed;
            case CompleteResult.AlreadyCompleted already:
                if (run == null || already.SameRun != false)
                {
                    session.Log($"{tag} exists on {naming.RemoteName} already and no marker is left: {normalized} is released{(already.TagRun != null ? $" (by run {already.TagRun})" : string.Empty)}.");
                }
                else
                {
                    session.Log(already.TagRun == null
                        ? $"vnr: warning: {tag} exists on {naming.RemoteName} already, but it names no run (no Versioneer-Run trailer), so vnr can't tell that this run ({run.Run}) released it. Check that {normalized} is the version this run published."
                        : $"vnr: warning: {tag} exists on {naming.RemoteName} already, released by run {already.TagRun}, not by this run ({run.Run}). Check that {normalized} is the version this run published.");
                }

                return AlreadyCompleted;
            case CompleteResult.MarkerMissing:
                throw new FormatException($"No marker {markerRef} and no tag {tag} on {naming.RemoteName}: vnr conclude didn't reserve {normalized}, or the marker was deleted.");
            case CompleteResult.TagElsewhere elsewhere:
                throw new FormatException($"{tag} on {naming.RemoteName} points to {(elsewhere.Commit == null ? "another commit" : ReleaseBase.Short(elsewhere.Commit))}, not to the commit of {markerRef}: {normalized} was released from another commit. Delete the marker if it is stale: git push {naming.RemoteName} :{markerRef}");
            case CompleteResult.NotOurs notOurs:
                throw new FormatException($"{markerRef} on {naming.RemoteName} isn't this build's reservation of {normalized} ({notOurs.Reason}), so it is kept and no tag is created: pass vnr conclude's {{MarkerId}} as --marker, and check that {normalized} is the version this build published.");
            default:
                throw new InvalidOperationException($"Unknown result {completed}.");
        }
    }

    private static async Task<string> AbandonAsync(Session session, LocalReleases releases, NuGetVersion version, RunIdentity? run, string? marker, CancellationToken cancellationToken)
    {
        var naming = releases.Naming;
        var normalized = version.ToNormalizedString();
        var markerRef = naming.MarkerRef(version);
        if (run == null && marker == null)
        {
            session.Log($"vnr: warning: kept {markerRef}: the publish was skipped, but vnr has no run identity (--run, or the CI system's) and no --marker to tell that the marker is this run's. Delete it if it is: git push {naming.RemoteName} :{markerRef}");
            return Kept;
        }

        var abandoned = await releases.Store.AbandonAsync(version, run, marker, cancellationToken).ConfigureAwait(false);
        switch (abandoned)
        {
            case AbandonResult.Deleted:
                session.Log($"The publish was skipped: deleted {markerRef}, this run's reservation of {normalized}, on {naming.RemoteName}.");
                return Abandoned;
            case AbandonResult.NotOurs notOurs:
                session.Log($"The publish was skipped, but {markerRef} is kept: {notOurs.Reason}.");
                return Kept;
            case AbandonResult.Missing:
                session.Log($"The publish was skipped, and {naming.RemoteName} has no marker {markerRef}: nothing to delete.");
                return Nothing;
            default:
                throw new InvalidOperationException($"Unknown result {abandoned}.");
        }
    }

    private static string Describe(PublishOutcome outcome) => outcome switch
    {
        PublishOutcome.Failure => "failed",
        PublishOutcome.Cancelled => "was cancelled",
        _ => "outcome is unknown (--publish-outcome is blank or not known)",
    };

    private static string Name(PublishOutcome outcome) => outcome switch
    {
        PublishOutcome.Success => "success",
        PublishOutcome.Skipped => "skipped",
        PublishOutcome.Failure => "failure",
        PublishOutcome.Cancelled => "cancelled",
        _ => "unknown",
    };

    private static void Write(CommandContext context, CompleteOptions options, string version, PublishOutcome outcome, string result, string tag)
    {
        if (options.OutputFormats is not { Count: > 0 } formats)
        {
            return;
        }

        object?[] values = [version, Name(outcome), result, tag, "\"", Environment.NewLine];
        OutputFormats.Write(formats, options.OutputFile == null ? null : context.FullPath(options.OutputFile), OutputFormats.CompleteNames, values, context.Out);
    }
}

/// <summary>The options of <c>vnr complete</c>.</summary>
/// <param name="Server">The server options; only <c>--config</c> is used, as <c>vnr complete</c> calls no server.</param>
/// <param name="Version">The version <c>vnr conclude</c> gave (<c>{Version}</c>); blank, or a prerelease, does nothing.</param>
/// <param name="Marker">The marker's object ID <c>vnr conclude</c> gave (<c>{MarkerId}</c>), or blank.</param>
/// <param name="PublishOutcome">How the publish ended: success, skipped, failure or cancelled; blank or unknown keeps the marker.</param>
/// <param name="Remote">The remote: <c>remote</c> in <c>versioneer.yml</c>, else <c>origin</c>, by default.</param>
/// <param name="TagPattern">The release tags and markers: <c>tagPattern</c> in <c>versioneer.yml</c>, else <c>v.*</c>, by default.</param>
/// <param name="Run">The run, <c>&lt;host&gt;/&lt;repository&gt;/&lt;run id&gt;</c>; the CI system's by default.</param>
/// <param name="RunAttempt">The run's attempt; the CI system's by default.</param>
/// <param name="OutputFormats">spt-style output formats with <see cref="OutputFormats.CompleteNames"/>.</param>
/// <param name="OutputFile">The file for <c>&gt;|format</c>.</param>
internal sealed record CompleteOptions(
    ServerOptions Server,
    string? Version,
    string? Marker = null,
    string? PublishOutcome = null,
    string? Remote = null,
    string? TagPattern = null,
    string? Run = null,
    string? RunAttempt = null,
    IReadOnlyList<string>? OutputFormats = null,
    string? OutputFile = null);
