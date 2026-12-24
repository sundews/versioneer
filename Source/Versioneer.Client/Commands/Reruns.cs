// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Reruns.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Linq;
using Versioneer.Client.ReleaseStore;
using Versioneer.Client.Runs;

/// <summary>
/// The re-run and second-release rules of <c>vnr prepare</c> and <c>vnr conclude</c> (ADR 0024): a run whose
/// <c>Versioneer-Run</c> trailer is on a release tag or pending marker gets that version back (whatever the attempt),
/// and a commit that is released already, or reserved by another run, isn't released again unless the version is forced.
/// </summary>
internal static class Reruns
{
    /// <summary>The warning when there is no run identity (choice C7).</summary>
    public const string NoRunIdentity = "the CI system names no run (host, repository and run ID), and --run isn't given: the marker gets no Versioneer-Run trailer, so a re-run of this run can't reuse its version and vnr complete --publish-outcome skipped keeps the marker. Pass --run <host>/<repository>/<run id>.";

    /// <summary>Describes a release tag or pending marker for messages.</summary>
    /// <param name="release">The release.</param>
    /// <returns>E.g. <c>release tag refs/tags/v.1.2.3</c>.</returns>
    public static string Describe(ReleaseRef release)
    {
        ArgumentNullException.ThrowIfNull(release);
        return $"{(release.Kind == ReleaseRefKind.Release ? "release tag" : "pending marker")} {release.RefName}";
    }

    /// <summary>Checks that a version a re-run reuses was built from the same commit.</summary>
    /// <param name="reused">The release of the run.</param>
    /// <param name="commit">The commit that is built now.</param>
    /// <param name="run">The run.</param>
    /// <exception cref="FormatException">The commits differ.</exception>
    public static void CheckCommit(ReleaseRef reused, string commit, RunIdentity run)
    {
        ArgumentNullException.ThrowIfNull(reused);
        ArgumentNullException.ThrowIfNull(run);
        if (reused.Commit != null && !string.Equals(reused.Commit, commit, StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException($"Run {run.Run} got {reused.Version.ToNormalizedString()} ({Describe(reused)}) for commit {ReleaseBase.Short(reused.Commit)}, but this attempt builds {ReleaseBase.Short(commit)}: a re-run must build the same commit. Start a new run.");
        }
    }

    /// <summary>
    /// Refuses a second release of a commit (choice C10): a release tag at the commit, or a pending marker of another
    /// run (or of no run) at it.
    /// </summary>
    /// <param name="catalog">The catalog, without the run's own release.</param>
    /// <param name="commit">The commit that is built.</param>
    /// <param name="run">The run, or <c>null</c>.</param>
    /// <param name="naming">The naming, for the remote.</param>
    /// <exception cref="FormatException">The commit is released or reserved already.</exception>
    public static void CheckSecondRelease(ReleaseCatalog catalog, string commit, RunIdentity? run, ReleaseNaming naming)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(naming);
        var atCommit = catalog.AtCommit(commit).ToList();
        if (atCommit.FirstOrDefault(x => x.Kind == ReleaseRefKind.Release) is { } released)
        {
            throw new FormatException($"{ReleaseBase.Short(commit)} is released already as {released.RefName}: a second release of the same commit is refused; pass --force-version to release it anyway.");
        }

        if (atCommit.FirstOrDefault(x => run == null || !run.SameRun(x.Trailers?.Run)) is { } reserved)
        {
            var owner = reserved.Trailers?.Run is { } other ? $", run {other}" : string.Empty;
            throw new FormatException($"{ReleaseBase.Short(commit)} is reserved already by {reserved.RefName}{owner}: a second release of the same commit is refused; pass --force-version to release it anyway, or delete the marker: git push {naming.RemoteName} :{reserved.RefName}");
        }
    }
}
