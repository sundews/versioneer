// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ConcludeCommand.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// <c>vnr conclude</c> (ADR 0022, ADR 0024): after the version analysis, numbers the version locally from the release
/// tags and pending markers it fetched, applying the bump (<c>--bump</c> or the sva result of <c>--analysis</c>) to the
/// release base, and for a stable version reserves it with a pending marker under the lease <c>vnr prepare</c> took,
/// then releases the lease. When the job didn't succeed so far, it only releases the lease. A prerelease (lease
/// <c>none</c>) is numbered locally without the server and reserves nothing.
/// </summary>
internal static class ConcludeCommand
{
    /// <summary>Runs the command.</summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code: 0 also when the job failed and the lease was released.</returns>
    /// <exception cref="FormatException">An option is invalid.</exception>
    public static async Task<int> RunAsync(CommandContext context, ConcludeOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);

        // The job's status decides first, before the stage file is read: a failed or cancelled job may have none.
        var status = ParseJobStatus(options.JobStatus, out var unknown);
        if (unknown != null)
        {
            context.Error.WriteLine($"vnr: warning: --job-status '{unknown}' isn't known; it counts as failure.");
        }

        if (status != JobStatus.Success)
        {
            // The job failed already; a lease that can't be read only gets a warning.
            Guid? leaseId = null;
            try
            {
                leaseId = Leases.TryParse(options.Lease, out var parsed) ? parsed : null;
            }
            catch (FormatException exception)
            {
                context.Error.WriteLine($"vnr: warning: {exception.Message}");
            }

            if (leaseId is { } id)
            {
                await ReleaseAsync(context, options, id).ConfigureAwait(false);
            }

            context.Error.WriteLine($"The job {(status == JobStatus.Cancelled ? "was cancelled" : "failed")}: no version is reserved{(leaseId != null ? " and the lease is released" : string.Empty)}.");
            return 0;
        }

        if (!Leases.TryParse(options.Lease, out var lease))
        {
            throw new FormatException($"--lease is empty: pass the lease vnr prepare wrote (its {{Lease}} output), or '{Leases.None}' for a prerelease. An empty lease means vnr prepare didn't run or failed.");
        }

        Session? session = null;
        try
        {
            var source = await StageResolver.ReadAsync(context, options.StageFile, options.Stage, options.Ref, cancellationToken).ConfigureAwait(false);
            session = Session.Create(context, options.Server);
            var stage = StageResolver.Resolve(session, source, new StageOverrides(options.PrereleaseFormat, options.Prefix, options.Postfix, options.Metadata, options.MetadataFormat));
            return await ConcludeLocal.RunAsync(session, options, stage, lease, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (lease is { } open)
        {
            // Whatever fails before the version is reserved (the stage, the repository, the configuration, the bump,
            // Ctrl-C) releases the lease, so the next build in line needn't wait for the keeper's hold time; a lease
            // released already in this session isn't released again.
            if (session != null)
            {
                await Builds.ReleaseLeaseAsync(session, options.Package, open).ConfigureAwait(false);
            }
            else
            {
                await ReleaseAsync(context, options, open).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            session?.Dispose();
        }
    }

    /// <summary>
    /// Parses the job's status: GitHub's <c>success</c>, <c>failure</c> and <c>cancelled</c>, Azure Pipelines'
    /// <c>Succeeded</c>, <c>SucceededWithIssues</c>, <c>Failed</c> and <c>Canceled</c>; blank is success.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <param name="unknown">The value when it isn't known (counted as failure), else <c>null</c>.</param>
    /// <returns>The status.</returns>
    internal static JobStatus ParseJobStatus(string? value, out string? unknown)
    {
        unknown = null;
        var trimmed = Builds.OptionValue(value);
        switch (trimmed?.ToLowerInvariant())
        {
            case null or "success" or "succeeded" or "succeededwithissues":
                return JobStatus.Success;
            case "failure" or "failed":
                return JobStatus.Failure;
            case "cancelled" or "canceled":
                return JobStatus.Cancelled;
            default:
                unknown = trimmed;
                return JobStatus.Failure;
        }
    }

    /// <summary>Releases a lease with a session of its own, best effort: a failure only gets a warning.</summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="id">The lease's ID.</param>
    /// <returns>A task.</returns>
    private static async Task ReleaseAsync(CommandContext context, ConcludeOptions options, Guid id)
    {
        try
        {
            using var session = Session.Create(context, options.Server);
            await Builds.ReleaseLeaseAsync(session, options.Package, id).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FormatException or IOException or UnauthorizedAccessException)
        {
            context.Error.WriteLine($"vnr: warning: couldn't release the lease {id}: {exception.Message}");
        }
    }
}

/// <summary>The options of <c>vnr conclude</c>.</summary>
/// <param name="Server">The server options.</param>
/// <param name="Lease">The lease <c>vnr prepare</c> wrote, or <c>none</c>.</param>
/// <param name="JobStatus">The job's status, e.g. <c>${{ job.status }}</c>; blank is success.</param>
/// <param name="StageFile">The stage file <c>spt stage</c> wrote; excludes <paramref name="Stage"/> and <paramref name="Ref"/>.</param>
/// <param name="Stage">A stage name: a configured stage, or a stage of its own (stable unless a prerelease format is given); the ref is matched without it.</param>
/// <param name="Ref">The git ref the stages are matched against: the CI system's, else git's, by default.</param>
/// <param name="Package">The package.</param>
/// <param name="Scheme">The scheme.</param>
/// <param name="Base">The base version before the first release.</param>
/// <param name="Bump">An explicit bump; excludes <paramref name="Analysis"/>.</param>
/// <param name="BumpInput">The text the bump regexes match, or <c>&lt;file</c>; the commit message by default.</param>
/// <param name="PrereleaseFormat">Overrides the stage's prerelease format, and makes the build a prerelease.</param>
/// <param name="Prefix">Overrides the prerelease prefix.</param>
/// <param name="Postfix">Overrides the prerelease postfix.</param>
/// <param name="Metadata">Overrides the build metadata.</param>
/// <param name="MetadataFormat">Overrides the metadata format.</param>
/// <param name="Parameter">The value of <c>{Parameter}</c>.</param>
/// <param name="Write">Manifests to write the version into; replaces the configured ones.</param>
/// <param name="OutputFormats">spt-compatible output formats.</param>
/// <param name="OutputFile">The file for <c>&gt;|format</c>.</param>
/// <param name="ForceVersion">On a stable stage, the version to reserve instead of numbering one (e.g. SPP_FORCE_VERSION_IF_SET); blank is none, a prerelease stage ignores it.</param>
/// <param name="Commit">The commit the version is built from; git's <c>HEAD</c>, else the CI's commit, by default.</param>
/// <param name="Hotfix">
/// Blank (or <c>null</c>) looks for a hotfix on the stage's hotfix branches only, <c>auto</c> on any branch, <c>true</c>
/// or <c>false</c> decides without looking (ADR 0023); a stable build passes <c>vnr prepare</c>'s <c>{Hotfix}</c>.
/// </param>
/// <param name="TagPattern">The release tags, a prefix followed by <c>*</c>: <c>tagPattern</c> in <c>versioneer.yml</c>, else <c>v.*</c>, by default.</param>
/// <param name="Analysis">The sva result file the bump comes from; a missing file is no bump (choice C6).</param>
/// <param name="Remote">The remote of the release tags and markers: <c>remote</c> in <c>versioneer.yml</c>, else <c>origin</c>, by default.</param>
/// <param name="Run">The run, <c>&lt;host&gt;/&lt;repository&gt;/&lt;run id&gt;</c>; the CI system's by default.</param>
/// <param name="RunAttempt">The run's attempt; the CI system's by default.</param>
/// <param name="Offline">Whether a prerelease reads the local refs only, without <c>ls-remote</c>.</param>
internal sealed record ConcludeOptions(
    ServerOptions Server,
    string? Lease,
    string? JobStatus = null,
    string? StageFile = null,
    string? Stage = null,
    string? Ref = null,
    string? Package = null,
    string? Scheme = null,
    string? Base = null,
    string? Bump = null,
    string? BumpInput = null,
    string? PrereleaseFormat = null,
    string? Prefix = null,
    string? Postfix = null,
    string? Metadata = null,
    string? MetadataFormat = null,
    string? Parameter = null,
    IReadOnlyList<string>? Write = null,
    IReadOnlyList<string>? OutputFormats = null,
    string? OutputFile = null,
    string? ForceVersion = null,
    string? Commit = null,
    string? Hotfix = null,
    string? TagPattern = null,
    string? Analysis = null,
    string? Remote = null,
    string? Run = null,
    string? RunAttempt = null,
    bool Offline = false);
