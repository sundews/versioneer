// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ConcludeCommand.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// <c>vnr conclude</c> (ADR 0022): after the version analysis, allocates the version with the lease
/// <c>vnr prepare</c> took, applying the analysis' bump to the release base stored on it, which ends the lease. When
/// the job didn't succeed so far, it only releases the lease. A prerelease (lease <c>none</c>) is allocated as
/// <c>vnr next --stage-file</c> does.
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

            context.Error.WriteLine($"The job {(status == JobStatus.Cancelled ? "was cancelled" : "failed")}: no version is allocated{(leaseId != null ? " and the lease is released" : string.Empty)}.");
            return 0;
        }

        if (!Leases.TryParse(options.Lease, out var lease))
        {
            throw new FormatException($"--lease is empty: pass the lease vnr prepare wrote (its {{Lease}} output), or '{Leases.None}' for a prerelease. An empty lease means vnr prepare didn't run or failed.");
        }

        var conclusion = new Conclusion(lease);
        try
        {
            if (string.IsNullOrWhiteSpace(options.Next.StageFile))
            {
                throw new FormatException("vnr conclude needs --stage-file, the file spt stage --stage-file wrote, as vnr prepare got it.");
            }

            return await NextCommand.RunAsync(context, options.Next, conclusion, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (conclusion is { LeaseId: { } open, HasSession: false })
        {
            // It failed before the allocation had a session (the stage file, the repository, the configuration), which
            // would have released the lease: release it here, so the next build in line needn't wait for the hold time.
            // An allocation the server saved already ended the lease; releasing it then changes nothing.
            await ReleaseAsync(context, options, open).ConfigureAwait(false);
            throw;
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
        var trimmed = NextCommand.OptionValue(value);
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
            using var session = Session.Create(context, options.Next.Server);
            await NextCommand.ReleaseAsync(session, options.Next.Package, id).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FormatException or IOException or UnauthorizedAccessException)
        {
            context.Error.WriteLine($"vnr: warning: couldn't release the lease {id}: {exception.Message}");
        }
    }
}

/// <summary>The options of <c>vnr conclude</c>.</summary>
/// <param name="Next">The options it shares with <c>vnr next</c>; it needs <c>--stage-file</c>.</param>
/// <param name="Lease">The lease <c>vnr prepare</c> wrote, or <c>none</c>.</param>
/// <param name="JobStatus">The job's status, e.g. <c>${{ job.status }}</c>; blank is success.</param>
internal sealed record ConcludeOptions(NextOptions Next, string? Lease, string? JobStatus);
