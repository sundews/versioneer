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
using Versioneer.Client.Api;
using Versioneer.Client.Output;
using Versioneer.Client.Runs;
using Versioneer.Domain.Versioning;

/// <summary>
/// Finds the release base (ADR 0022): the highest stable version whose commit is on the history of the commit that is
/// built, from the versions Versioneer recorded with their commits; without one, the highest release tag on the history;
/// before the first release, none. <c>vnr prepare</c> finds it while it holds the package's lease. With a patch step
/// above 1 it also tells whether the build is a hotfix of the base (ADR 0023).
/// </summary>
internal static class ReleaseBase
{
    /// <summary>The default pattern of release tags, SPP's <c>v.{Version}</c>.</summary>
    public const string DefaultTagPattern = "v.*";

    /// <summary>The source of a release base found among the versions Versioneer stores.</summary>
    public const string VersioneerSource = "versioneer";

    /// <summary>The source of a release base found only from a release tag (the tag fallback).</summary>
    public const string TagSource = "tag";

    /// <summary>The most releases read: the server's largest page.</summary>
    public const int ReleaseLimit = 1000;

    /// <summary>How many releases <see cref="NewestAncestorAsync"/> asks git about one by one before it lists the history.</summary>
    internal const int AncestorQueries = 16;

    /// <summary>How many releases one git run of <see cref="IsHotfixAsync"/> takes, which keeps the command line short.</summary>
    internal const int AncestryBatch = 100;

    /// <summary>The message for a shallow clone, whose history can't show which releases are ancestors.</summary>
    internal const string ShallowMessage = "The clone is shallow, so vnr can't tell which releases are on its history: fetch the full history (actions/checkout fetch-depth: 0).";

    /// <summary>The problem code of a package the server doesn't know.</summary>
    private const string PackageNotFound = "PackageNotFound";

    /// <summary>Checks that the working directory is a full clone, before a lease is taken.</summary>
    /// <param name="directory">The working directory.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    /// <exception cref="FormatException">It isn't in a repository, or the clone is shallow.</exception>
    public static async Task RequireHistoryAsync(string directory, CancellationToken cancellationToken)
    {
        if (await Git.IsShallowAsync(directory, cancellationToken).ConfigureAwait(false) is not { } shallow)
        {
            throw new FormatException($"vnr needs the git repository of the build to find the release base, and {directory} isn't in one.");
        }

        if (shallow)
        {
            throw new FormatException(ShallowMessage);
        }
    }

    /// <summary>Finds the release base of a commit, without looking for a hotfix (patch step 1).</summary>
    /// <param name="session">The session.</param>
    /// <param name="package">The package.</param>
    /// <param name="commit">The commit that is built.</param>
    /// <param name="tagPattern">The release tags' glob for the fallback, or <c>null</c> for <see cref="DefaultTagPattern"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The release base; its version is <c>null</c> before the first release.</returns>
    public static Task<Found> FindAsync(Session session, string package, string commit, string? tagPattern, CancellationToken cancellationToken) =>
        FindAsync(session, package, commit, tagPattern, PatchSteps.Default, cancellationToken);

    /// <summary>Finds the release base of a commit, and with a patch step above 1 whether the build is a hotfix of it.</summary>
    /// <param name="session">The session.</param>
    /// <param name="package">The package.</param>
    /// <param name="commit">The commit that is built.</param>
    /// <param name="tagPattern">The release tags' glob for the fallback, or <c>null</c> for <see cref="DefaultTagPattern"/>.</param>
    /// <param name="patchStep">The package's patch step from the server (ADR 0023); a hotfix is only looked for above 1.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The release base; its version is <c>null</c> before the first release.</returns>
    public static Task<Found> FindAsync(Session session, string package, string commit, string? tagPattern, int patchStep, CancellationToken cancellationToken) =>
        FindAsync(session, package, commit, tagPattern, patchStep, false, cancellationToken);

    /// <summary>Finds the release base of a commit, and with a patch step above 1 whether the build is a hotfix of it.</summary>
    /// <param name="session">The session.</param>
    /// <param name="package">The package.</param>
    /// <param name="commit">The commit that is built.</param>
    /// <param name="tagPattern">The release tags' glob for the fallback, or <c>null</c> for <see cref="DefaultTagPattern"/>.</param>
    /// <param name="patchStep">The package's patch step from the server (ADR 0023); a hotfix is only looked for above 1.</param>
    /// <param name="preview">Whether the build is a prerelease, whose hotfix <c>vnr next</c> and <c>vnr conclude</c> decide (for the log's way out).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The release base; its version is <c>null</c> before the first release.</returns>
    public static async Task<Found> FindAsync(Session session, string package, string commit, string? tagPattern, int patchStep, bool preview, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var directory = session.Context.WorkingDirectory;
        var page = await ListReleasesAsync(session.RequireClient, package, cancellationToken).ConfigureAwait(false);
        if (await NewestAncestorAsync(directory, page.Items, commit, cancellationToken).ConfigureAwait(false) is { } release)
        {
            session.Log($"Release base: {release.Version} (commit {Short(release.Commit!)}), the highest stable version of {package} on the history of {Short(commit)}.");
            var releases = page.Items.Where(x => x.Commit != null).Select(x => (x.Version, x.Commit!));
            var hotfix = await IsHotfixAsync(session, release.Version, releases, patchStep, commit, preview, cancellationToken).ConfigureAwait(false);
            return new Found(release.Version, release.Commit, VersioneerSource, hotfix);
        }

        WarnIfLimited(session, package, page, commit);
        var pattern = tagPattern ?? DefaultTagPattern;
        if (await HighestTagAsync(directory, pattern, commit, cancellationToken).ConfigureAwait(false) is { } tag)
        {
            session.Log($"Release base: {tag.Version} (commit {Short(tag.Commit)}), from the tag {tag.Tag}: no version of {package} with a commit is on the history of {Short(commit)}.");
            var hotfix = patchStep > 1 && await IsHotfixAsync(session, tag.Version, await TaggedVersionsAsync(directory, pattern, cancellationToken).ConfigureAwait(false), patchStep, commit, preview, cancellationToken).ConfigureAwait(false);
            return new Found(tag.Version, tag.Commit, TagSource, hotfix);
        }

        session.Log($"No release yet: no version of {package} with a commit, and no tag matching {pattern}, is on the history of {Short(commit)}.");
        return new Found(null, null, null);
    }

    /// <summary>
    /// Tells whether a build is a hotfix of its release base A (ADR 0023): with a patch step above 1, a stable release R
    /// in A's <c>Major.Minor</c> at or above the boundary after A (so not a hotfix of A) has a commit that the build
    /// isn't on the history of (the build diverged from it). R isn't on the build's history either, since A is the
    /// highest release there. When the build IS on the history of such an R, it is a stale run, not a hotfix: the
    /// server refuses it as out of order. When git can't tell (a release's commit isn't in the clone), it isn't a hotfix
    /// either, so the out-of-order refusal stands; <c>--hotfix true</c> overrides that (of <c>vnr prepare</c>, or of
    /// <c>vnr next</c> and <c>vnr conclude</c> on a prerelease).
    /// </summary>
    /// <param name="session">The session, for the log.</param>
    /// <param name="baseVersion">The release base A.</param>
    /// <param name="releases">The releases with their commits.</param>
    /// <param name="patchStep">The package's patch step.</param>
    /// <param name="commit">The commit that is built.</param>
    /// <param name="preview">
    /// Whether the build is a prerelease: its hotfix is decided by <c>vnr next</c> and <c>vnr conclude</c>, so the log
    /// names their <c>--hotfix</c> as the way out rather than <c>vnr prepare</c>'s.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><c>true</c> for a hotfix.</returns>
    internal static async Task<bool> IsHotfixAsync(Session session, string baseVersion, IEnumerable<(string Version, string Commit)> releases, int patchStep, string commit, bool preview, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var wayOut = preview ? "build the prerelease (vnr next or vnr conclude) with" : "prepare it with";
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
            var descendants = await Git.AncestryPathAsync(session.Context.WorkingDirectory, commit, batch.Select(x => x.Commit), cancellationToken).ConfigureAwait(false);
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

    /// <summary>Lists the package's stable releases with their commits, newest version first.</summary>
    /// <param name="client">The client.</param>
    /// <param name="package">The package.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The releases; an empty page for a package the server doesn't know yet.</returns>
    internal static async Task<VersionPage> ListReleasesAsync(VersioneerClient client, string package, CancellationToken cancellationToken)
    {
        try
        {
            return await client.ListReleasesAsync(package, true, true, ReleaseLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (VersioneerApiException exception) when (exception.Code == PackageNotFound)
        {
            return new VersionPage([], null);
        }
    }

    /// <summary>Finds the first release, in the given order, whose commit is an ancestor of a commit, or the commit itself.</summary>
    /// <param name="directory">The repository.</param>
    /// <param name="releases">The releases, newest version first.</param>
    /// <param name="commit">The commit whose history counts.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The release, or <c>null</c>.</returns>
    internal static async Task<VersionEntry?> NewestAncestorAsync(string directory, IEnumerable<VersionEntry> releases, string commit, CancellationToken cancellationToken)
    {
        // The newest release is usually on the history, so the first few are asked one by one; past them (a maintenance
        // branch of a busy package) one git run lists the history instead of one run per release.
        IReadOnlySet<string>? history = null;
        var asked = 0;
        foreach (var release in releases)
        {
            if (release.Commit == null)
            {
                continue;
            }

            if (asked < AncestorQueries)
            {
                asked++;
                if (await Git.IsAncestorAsync(directory, release.Commit, commit, cancellationToken).ConfigureAwait(false))
                {
                    return release;
                }

                continue;
            }

            history ??= await Git.HistoryAsync(directory, commit, cancellationToken).ConfigureAwait(false);
            if (history.Contains(release.Commit))
            {
                return release;
            }
        }

        return null;
    }

    /// <summary>
    /// Warns when the list of releases is full and none of them is on the history: the list holds only the newest
    /// <see cref="ReleaseLimit"/> versions, so an older release on the history (a maintenance branch's) isn't in it.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="package">The package.</param>
    /// <param name="releases">The releases read.</param>
    /// <param name="commit">The commit whose history counts.</param>
    internal static void WarnIfLimited(Session session, string package, VersionPage releases, string commit)
    {
        if (releases.Items.Count >= ReleaseLimit)
        {
            session.Log($"vnr: warning: vnr read the newest {ReleaseLimit} releases of {package}, and none of them is on the history of {Short(commit)}; an older release on it isn't seen.");
        }
    }

    /// <summary>Shortens a commit for messages, as git does.</summary>
    /// <param name="commit">The commit.</param>
    /// <returns>Its first 7 digits.</returns>
    internal static string Short(string commit) => commit.Length > 7 ? commit[..7] : commit;

    /// <summary>
    /// Finds the highest stable version among the tags that match the pattern and are on the history; the version is
    /// what follows the pattern's literal prefix (the text before its first <c>*</c>, <c>?</c> or <c>[</c>).
    /// </summary>
    /// <param name="directory">The repository.</param>
    /// <param name="pattern">The tag glob.</param>
    /// <param name="commit">The commit whose history counts.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The version, its commit and the tag, or <c>null</c>.</returns>
    internal static async Task<(string Version, string Commit, string Tag)?> HighestTagAsync(string directory, string pattern, string commit, CancellationToken cancellationToken)
    {
        var prefix = Prefix(pattern);
        (NuGetVersion Version, string Commit, string Tag)? highest = null;
        foreach (var (tag, tagged) in await Git.MergedTagsAsync(directory, pattern, commit, cancellationToken).ConfigureAwait(false))
        {
            if (tag.StartsWith(prefix, StringComparison.Ordinal)
                && NuGetVersion.TryParse(tag[prefix.Length..], out var version)
                && !version.IsPrerelease
                && (highest == null || VersionComparer.Version.Compare(version, highest.Value.Version) > 0))
            {
                highest = (version, tagged, tag);
            }
        }

        if (highest is not { } found)
        {
            return null;
        }

        // for-each-ref peels an annotated tag one level only; a tag of a tag needs git to peel it to its commit.
        var peeled = await Git.ResolveCommitAsync(directory, $"refs/tags/{found.Tag}", cancellationToken).ConfigureAwait(false) ?? found.Commit;
        return (found.Version.ToNormalizedString(), peeled, found.Tag);
    }

    /// <summary>Lists the stable versions of all tags that match a pattern, on any history, with their commits.</summary>
    /// <param name="directory">The repository.</param>
    /// <param name="pattern">The tag glob; the version follows its literal prefix.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The versions and their commits (or, for a tag of a tag, the inner tag, which git peels).</returns>
    internal static async Task<IReadOnlyList<(string Version, string Commit)>> TaggedVersionsAsync(string directory, string pattern, CancellationToken cancellationToken)
    {
        var prefix = Prefix(pattern);
        var versions = new List<(string Version, string Commit)>();
        foreach (var (tag, tagged) in await Git.TagsAsync(directory, pattern, cancellationToken).ConfigureAwait(false))
        {
            if (tag.StartsWith(prefix, StringComparison.Ordinal) && NuGetVersion.TryParse(tag[prefix.Length..], out var version) && !version.IsPrerelease)
            {
                // A tag of a tag is peeled one level only, but git merge-base peels the rest.
                versions.Add((version.ToNormalizedString(), tagged));
            }
        }

        return versions;
    }

    private static string Prefix(string pattern)
    {
        var wildcard = pattern.IndexOfAny(['*', '?', '[']);
        return wildcard < 0 ? pattern : pattern[..wildcard];
    }

    /// <summary>A release base.</summary>
    /// <param name="Version">The version, or <c>null</c> before the first release.</param>
    /// <param name="Commit">Its commit, or <c>null</c>.</param>
    /// <param name="Source"><c>versioneer</c>, <c>tag</c>, or <c>null</c>.</param>
    /// <param name="Hotfix">Whether the build is a hotfix of it (ADR 0023).</param>
    internal sealed record Found(string? Version, string? Commit, string? Source, bool Hotfix = false);
}
