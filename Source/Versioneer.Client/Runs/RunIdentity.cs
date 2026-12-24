// --------------------------------------------------------------------------------------------------------------------
// <copyright file="RunIdentity.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Runs;

using System;
using System.Globalization;

/// <summary>
/// The identity of a CI run, written into a pending marker's <c>Versioneer-Run</c> trailer so a re-run of the same run
/// finds the version it reserved: the CI system's host, the repository and the run's ID, plus the attempt when the CI
/// system counts attempts.
/// </summary>
/// <param name="Run">The run, <c>&lt;host&gt;/&lt;repository&gt;/&lt;run id&gt;</c>, e.g. <c>github.com/owner/repo/123</c>.</param>
/// <param name="Attempt">
/// The attempt, counted from 1, or <c>null</c> when neither <c>--run-attempt</c> nor the CI system gives one. Without an
/// attempt no <c>Versioneer-Run-Attempt</c> trailer is written and nothing is matched on the attempt alone.
/// </param>
internal sealed record RunIdentity(string Run, int? Attempt)
{
    /// <summary>Resolves the run identity: the options win over what the CI system gives.</summary>
    /// <param name="ci">The CI run, or <c>null</c> outside CI.</param>
    /// <param name="runOption"><c>--run</c>, the full <c>&lt;host&gt;/&lt;repository&gt;/&lt;run id&gt;</c>, or blank.</param>
    /// <param name="attemptOption"><c>--run-attempt</c>, a positive number, or blank.</param>
    /// <returns>The identity, or <c>null</c> when there is none: no <c>--run</c>, and the CI system names no host, repository or run ID.</returns>
    /// <exception cref="FormatException">An option is invalid, or <c>--run-attempt</c> is given without a run.</exception>
    public static RunIdentity? Resolve(CiRun? ci, string? runOption, string? attemptOption)
    {
        int? attempt = null;
        if (!string.IsNullOrWhiteSpace(attemptOption))
        {
            var trimmed = attemptOption.Trim();
            attempt = int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1
                ? number
                : throw new FormatException($"--run-attempt '{trimmed}' isn't a positive whole number, e.g. 1.");
        }

        string? run;
        if (!string.IsNullOrWhiteSpace(runOption))
        {
            run = runOption.Trim();
            if (!IsRun(run))
            {
                throw new FormatException($"--run '{run}' isn't <host>/<repository>/<run id>, e.g. github.com/owner/repo/123: it needs at least three parts separated by /, none of them empty, and no control characters.");
            }
        }
        else
        {
            run = ci is { Host: { } host, Repository: { } repository, RunId: { } runId } ? $"{host}/{repository}/{runId}" : null;
            if (run != null && !IsRun(run))
            {
                run = null;
            }
        }

        if (run == null)
        {
            return attempt == null
                ? null
                : throw new FormatException("--run-attempt needs a run: pass --run <host>/<repository>/<run id>, as the CI system doesn't name the run.");
        }

        return new RunIdentity(run, attempt ?? ci?.Attempt);
    }

    /// <summary>Gets a value indicating whether a marker's <c>Versioneer-Run</c> trailer names this run, whatever the attempt.</summary>
    /// <param name="trailerRun">The trailer's value, or <c>null</c>.</param>
    /// <returns><c>true</c> if it is the same run, compared ordinally.</returns>
    public bool SameRun(string? trailerRun) => string.Equals(this.Run, trailerRun, StringComparison.Ordinal);

    private static bool IsRun(string run)
    {
        foreach (var character in run)
        {
            if (char.IsControl(character))
            {
                return false;
            }
        }

        var parts = run.Split('/');
        return parts.Length >= 3 && Array.TrueForAll(parts, x => x.Trim().Length > 0);
    }
}
