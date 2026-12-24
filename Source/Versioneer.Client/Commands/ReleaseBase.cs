// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseBase.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Versioneer.Client.ReleaseStore;
using Versioneer.Domain.Versioning;

/// <summary>
/// Finds the release base (ADR 0022, ADR 0024): the highest release tag or pending marker whose commit is on the history
/// of the commit that is built; before the first release, none. <c>vnr prepare</c> and <c>vnr conclude</c> find it from
/// the release catalog, the tags and markers git knows after a fetch. With a patch step above 1 it also tells whether
/// the build is a hotfix of the base (ADR 0023).
/// </summary>
internal static class ReleaseBase
{
    /// <summary>The default pattern of release tags, SPP's <c>v.{Version}</c>.</summary>
    public const string DefaultTagPattern = ReleaseNaming.DefaultTagPattern;

    /// <summary>The source of a release base found from a release tag.</summary>
    public const string TagSource = "tag";

    /// <summary>The source of a release base found from a pending marker.</summary>
    public const string MarkerSource = "marker";

    /// <summary>How many releases one git run of <see cref="IsHotfixAsync"/> takes, which keeps the command line short.</summary>
    internal const int AncestryBatch = 100;

    /// <summary>The message for a shallow clone, whose history can't show which releases are ancestors.</summary>
    internal const string ShallowMessage = "The clone is shallow, so vnr can't tell which releases are on its history: fetch the full history (actions/checkout fetch-depth: 0).";

    /// <summary>Checks that the working directory is a full clone, before a lease is taken.</summary>
    /// <param name="directory">The working directory.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    /// <exception cref="FormatException">It isn't in a repository, or the clone is shallow.</exception>
    public static Task RequireHistoryAsync(string directory, CancellationToken cancellationToken) =>
        RequireHistoryAsync(new GitRepositoryHistory(directory), directory, cancellationToken);

    /// <summary>Checks that the repository is a full clone.</summary>
    /// <param name="history">The repository's history.</param>
    /// <param name="directory">The working directory, for the message.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    /// <exception cref="FormatException">It isn't in a repository, or the clone is shallow.</exception>
    public static async Task RequireHistoryAsync(IRepositoryHistory history, string directory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(history);
        if (await history.IsShallowAsync(cancellationToken).ConfigureAwait(false) is not { } shallow)
        {
            throw new FormatException($"vnr needs the git repository of the build to find the release base, and {directory} isn't in one.");
        }

        if (shallow)
        {
            throw new FormatException(ShallowMessage);
        }
    }

    /// <summary>
    /// Gets the release base of a commit from a catalog, and with a patch step above 1 whether the build is a hotfix of
    /// it: a release tag or pending marker in the base's <c>Major.Minor</c> above its room on a history the build isn't
    /// on (<see cref="IsHotfixAsync"/>).
    /// </summary>
    /// <param name="session">The session, for the log.</param>
    /// <param name="history">The repository's history.</param>
    /// <param name="catalog">The release tags and pending markers.</param>
    /// <param name="releaseBase">The release base A, usually <see cref="ReleaseCatalog.Base"/>, or <c>null</c>.</param>
    /// <param name="tagPattern">The tag pattern, for the log.</param>
    /// <param name="commit">The commit that is built.</param>
    /// <param name="patchStep">The patch step as it counts; a hotfix is only looked for above 1.</param>
    /// <param name="preview">Whether the build is a prerelease, whose hotfix <c>vnr conclude</c> decides (for the log's way out).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The release base; its version is <c>null</c> before the first release.</returns>
    public static async Task<Found> FromCatalogAsync(
        Session session,
        IRepositoryHistory history,
        ReleaseCatalog catalog,
        ReleaseRef? releaseBase,
        string tagPattern,
        string commit,
        int patchStep,
        bool preview,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(catalog);
        if (releaseBase == null)
        {
            session.Log($"No release yet: no release tag or pending marker matching {tagPattern} is on the history of {Short(commit)}.");
            return new Found(null, null, null);
        }

        var version = releaseBase.Version.ToNormalizedString();
        var source = SourceOf(releaseBase);
        session.Log($"Release base: {version} (commit {Short(releaseBase.Commit ?? string.Empty)}), from the {(source == TagSource ? "release tag" : "pending marker")} {releaseBase.RefName}: the highest release tag or pending marker on the history of {Short(commit)}.");
        var hotfix = await IsHotfixAsync(session, history, version, catalog.WithCommits, patchStep, commit, preview, cancellationToken).ConfigureAwait(false);
        return new Found(version, releaseBase.Commit, source, hotfix);
    }

    /// <summary>Gets the source of a release base: <see cref="TagSource"/> or <see cref="MarkerSource"/>.</summary>
    /// <param name="release">The release tag or pending marker.</param>
    /// <returns>The source.</returns>
    public static string SourceOf(ReleaseRef release)
    {
        ArgumentNullException.ThrowIfNull(release);
        return release.Kind == ReleaseRefKind.Release ? TagSource : MarkerSource;
    }

    /// <summary>
    /// Tells whether a build is a hotfix of its release base A (ADR 0023): with a patch step above 1, a release R
    /// in A's <c>Major.Minor</c> at or above the boundary after A (so not a hotfix of A) has a commit that the build
    /// isn't on the history of (the build diverged from it). R isn't on the build's history either, since A is the
    /// highest release there. When the build IS on the history of such an R, it is a stale run, not a hotfix: the
    /// numbering refuses it as out of order. When git can't tell (a release's commit isn't in the clone), it isn't a
    /// hotfix either, so the out-of-order refusal stands; <c>--hotfix true</c> overrides that.
    /// </summary>
    /// <param name="session">The session, for the log.</param>
    /// <param name="history">The repository's history.</param>
    /// <param name="baseVersion">The release base A.</param>
    /// <param name="releases">The release tags and pending markers with their commits, on any history.</param>
    /// <param name="patchStep">The patch step as it counts.</param>
    /// <param name="commit">The commit that is built.</param>
    /// <param name="preview">
    /// Whether the build is a prerelease: its hotfix is decided by <c>vnr conclude</c>, so the log
    /// names its <c>--hotfix</c> as the way out rather than <c>vnr prepare</c>'s.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><c>true</c> for a hotfix.</returns>
    internal static async Task<bool> IsHotfixAsync(Session session, IRepositoryHistory history, string baseVersion, IEnumerable<(string Version, string Commit)> releases, int patchStep, string commit, bool preview, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(history);
        var wayOut = preview ? "build the prerelease (vnr conclude) with" : "prepare it with";
        if (patchStep <= 1 || !NuGetVersion.TryParse(baseVersion, out var release))
        {
            return false;
        }

        var boundary = PatchSteps.Boundary(release.Patch, patchStep);
        var above = releases
            .Select(x => (Version: NuGetVersion.TryParse(x.Version, out var parsed) ? parsed : null, x.Commit))
            .Where(x => x.Version is { IsPrerelease: false } version && version.Major == release.Major && version.Minor == release.Minor && version.Patch >= boundary)
            .DistinctBy(x => x.Version!.ToNormalizedString())
            .OrderBy(x => x.Version!, VersionComparer.Version)
            .ToList();
        if (above.Count == 0)
        {
            return false;
        }

        // One git run per batch of releases (not one per release) lists what descends from the build towards them: a
        // release among it, or anything at all, means the build is on that release's history.
        foreach (var batch in above.Chunk(AncestryBatch))
        {
            var descendants = await history.DescendantsTowardsAsync(commit, batch.Select(x => x.Commit), cancellationToken).ConfigureAwait(false);
            if (descendants == null)
            {
                var listed = string.Join(", ", batch.Take(5).Select(x => $"{x.Version!.ToNormalizedString()} (commit {Short(x.Commit)})")) + (batch.Length > 5 ? " and more" : string.Empty);
                session.Log($"Not a hotfix: git can't tell whether {Short(commit)} is on the history of {listed}, released after {release.ToNormalizedString()} (is a commit missing from the clone? fetch all branches and tags). If the build is a hotfix, {wayOut} --hotfix true.");
                return false;
            }

            if (descendants.Count > 0)
            {
                var (version, releaseCommit) = batch.FirstOrDefault(x => descendants.Contains(x.Commit), batch[0]);
                var named = descendants.Contains(releaseCommit) ? $"{version!.ToNormalizedString()} (commit {Short(releaseCommit)})" : $"a release from {version!.ToNormalizedString()} on";
                session.Log($"Not a hotfix: {Short(commit)} is on the history of {named}, released after it; a stale build of an older commit.");
                return false;
            }
        }

        var first = above[0];
        var instead = preview
            ? $"{wayOut} --hotfix false, or merge that history first"
            : $"{wayOut} --hotfix false and bump to a new line, or merge that history first";
        session.Log($"Hotfix of {release.ToNormalizedString()}: {first.Version!.ToNormalizedString()} (commit {Short(first.Commit)}) continued line {release.Major}.{release.Minor} on another history, which {Short(commit)} isn't on; the version is the next patch in the room of {release.ToNormalizedString()} (patch step {patchStep}). If this build continues the line instead (it is main), {instead}.");
        return true;
    }

    /// <summary>Shortens a commit for messages, as git does.</summary>
    /// <param name="commit">The commit.</param>
    /// <returns>Its first 7 digits.</returns>
    internal static string Short(string commit) => commit.Length > 7 ? commit[..7] : commit;

    /// <summary>A release base.</summary>
    /// <param name="Version">The version, or <c>null</c> before the first release.</param>
    /// <param name="Commit">Its commit, or <c>null</c>.</param>
    /// <param name="Source"><c>tag</c>, <c>marker</c>, or <c>null</c>.</param>
    /// <param name="Hotfix">Whether the build is a hotfix of it (ADR 0023).</param>
    internal sealed record Found(string? Version, string? Commit, string? Source, bool Hotfix = false)
    {
        /// <summary>Gets the <c>--since</c> value of the version analysis: <c>commit:&lt;BaseCommit&gt;</c>, or empty without a base.</summary>
        public string Since => this.Commit == null ? string.Empty : $"commit:{this.Commit}";
    }
}
