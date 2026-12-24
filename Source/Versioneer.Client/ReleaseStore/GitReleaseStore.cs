// --------------------------------------------------------------------------------------------------------------------
// <copyright file="GitReleaseStore.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Versioneer.Client.Runs;
using Versioneer.Domain.Versioning;

/// <summary>
/// Keeps versions as git refs on a remote: release tags (<c>refs/tags/v.1.3.20</c>) and pending markers
/// (<c>refs/versioneer/pending/v.1.3.20</c>), both annotated tag objects whose messages carry
/// <see cref="MarkerTrailers"/>. A marker is created with a create-only push and read back with <c>git ls-remote</c>;
/// a release is completed by an atomic push that creates the tag and deletes the marker, or, on hosts without
/// <c>--atomic</c>, by the two pushes in that order. git runs with <c>LC_ALL=C</c>, in UTF-8, and its pushes skip
/// hooks (<c>--no-verify</c>), since they push refs, not code. It needs git 2.31 or later.
/// </summary>
internal sealed partial class GitReleaseStore : IReleaseStore
{
    /// <summary>The oldest git version the store works with: <c>git mktag</c> checks its input since 2.31.</summary>
    public static readonly Version MinimumGitVersion = new(2, 31);

    private const string PeeledSuffix = "^{}";
    private const string ListFormat = "--format=%(refname)%00%(objecttype)%00%(objectname)%00%(*objecttype)%00%(*objectname)%00%(contents)%1e";
    private const char RecordSeparator = '\u001e';

    /// <summary>How every fetch starts, without the user's <c>fetch.prune</c> and <c>fetch.pruneTags</c>, which delete tags of theirs.</summary>
    private static readonly string[] Fetch = ["fetch", "--no-prune", "--no-prune-tags", "--no-tags", "--no-recurse-submodules"];

    private readonly string directory;
    private readonly ReleaseNaming naming;
    private readonly IRepositoryHistory history;
    private readonly TaggerIdentity tagger;
    private readonly Dictionary<string, string> environment;
    private Task? gitCheck;
    private bool? atomicComplete;

    /// <summary>Initializes a new instance of the <see cref="GitReleaseStore"/> class.</summary>
    /// <param name="directory">A folder in the repository that is built.</param>
    /// <param name="naming">How release tags and pending markers are named, and the remote.</param>
    /// <param name="history">The repository's history.</param>
    /// <param name="tagger">The tagger of the tag objects.</param>
    /// <param name="environment">Environment variables for git besides the store's own, or <c>null</c>; tests isolate git's configuration with them.</param>
    public GitReleaseStore(string directory, ReleaseNaming naming, IRepositoryHistory history, TaggerIdentity tagger, IReadOnlyDictionary<string, string>? environment = null)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(naming);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(tagger);
        this.directory = directory;
        this.naming = naming;
        this.history = history;
        this.tagger = tagger;

        // The messages vnr reads from git (e.g. "does not support --atomic") are the untranslated ones.
        this.environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["LC_ALL"] = "C",
            ["LANGUAGE"] = "C",
        };
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            this.environment[name] = value;
        }
    }

    /// <inheritdoc/>
    public ReleaseStoreCapabilities Capabilities => new(this.atomicComplete);

    private string Remote => this.naming.Remote;

    /// <summary>
    /// Gets how every push starts. The user's configuration must not change what is pushed: <c>push.followTags</c> would
    /// add their other tags, even to a delete, <c>push.recurseSubmodules</c> their submodules, and a mirror clone
    /// (<c>remote.&lt;name&gt;.mirror</c>) refuses to push single refs.
    /// </summary>
    private string[] Push =>
    [
        .. this.Remote.Contains(':', StringComparison.Ordinal) || this.Remote.Contains('=', StringComparison.Ordinal) ? Array.Empty<string>() : ["-c", $"remote.{this.Remote}.mirror=false"],
        "push",
        "--porcelain",
        "--no-verify",
        "--no-follow-tags",
        "--recurse-submodules=no",
    ];

    /// <inheritdoc/>
    public async Task SyncAsync(CancellationToken cancellationToken)
    {
        await this.RequireGitAsync(cancellationToken).ConfigureAwait(false);

        // Only the release tags and the markers, forced and pruned within their refspecs: other tags and refs stay, and
        // --prune-tags (which would prune every tag) is never used.
        var (exitCode, _, error) = await this.GitAsync(cancellationToken, [.. Fetch, "--prune", this.Remote, .. this.naming.FetchRefspecs()]).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new ReleaseStoreException($"git fetch {this.naming.RemoteName} failed: {error.Trim()}");
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ReleaseRef>> ListLocalAsync(string? head, CancellationToken cancellationToken)
    {
        await this.RequireGitAsync(cancellationToken).ConfigureAwait(false);
        var patterns = this.naming.ListPatterns();
        var (exitCode, output, error) = await this.GitAsync(cancellationToken, ["for-each-ref", ListFormat, .. patterns]).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new ReleaseStoreException($"git for-each-ref failed: {error.Trim()}");
        }

        var merged = new HashSet<string>(StringComparer.Ordinal);
        if (head != null)
        {
            if (head.Length == 0 || head.StartsWith('-'))
            {
                throw new ArgumentException($"'{head}' isn't a commit.", nameof(head));
            }

            var (mergedExitCode, mergedOutput, mergedError) = await this.GitAsync(cancellationToken, ["for-each-ref", "--merged", head, "--format=%(refname)", .. patterns]).ConfigureAwait(false);
            if (mergedExitCode != 0)
            {
                throw new ReleaseStoreException($"git for-each-ref --merged {head} failed: {mergedError.Trim()}");
            }

            merged.UnionWith(Lines(mergedOutput));
        }

        var entries = new List<ReleaseRef>();
        foreach (var record in output.Split(RecordSeparator))
        {
            var text = record.StartsWith("\r\n", StringComparison.Ordinal) ? record[2..] : record.TrimStart('\n');
            var fields = text.Split('\0', 6);
            if (fields.Length < 6 || !this.naming.TryParseRef(fields[0], out var version, out var kind))
            {
                continue;
            }

            var (refName, type, objectId, peeledType, peeled, contents) = (fields[0], fields[1], fields[2], fields[3], fields[4], fields[5]);
            string? commit;
            MarkerTrailers? trailers = null;
            if (type == "commit")
            {
                commit = CommitSha.TryNormalize(objectId, out var normalized) ? normalized : null;
            }
            else if (type == "tag")
            {
                // for-each-ref peels one level; a tag of a tag needs git to peel it to its commit.
                commit = peeledType == "commit" && CommitSha.TryNormalize(peeled, out var normalized)
                    ? normalized
                    : await this.PeelAsync(refName, cancellationToken).ConfigureAwait(false);
                trailers = MarkerTrailers.Parse(contents);
            }
            else
            {
                continue;
            }

            if (commit == null)
            {
                continue;
            }

            entries.Add(new ReleaseRef(version, kind, refName, objectId.ToLowerInvariant(), commit, trailers, merged.Contains(refName)));
        }

        return entries;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ReleaseRef>> ListRemoteAsync(string? head, CancellationToken cancellationToken)
    {
        await this.RequireGitAsync(cancellationToken).ConfigureAwait(false);
        var refs = await this.LsRemoteAsync(this.naming.ListPatterns(), cancellationToken).ConfigureAwait(false);
        var found = new List<(NuGetVersion Version, ReleaseRefKind Kind, RemoteRef Ref, string? Commit)>();
        foreach (var remoteRef in refs)
        {
            if (this.naming.TryParseRef(remoteRef.Name, out var version, out var kind))
            {
                found.Add((version, kind, remoteRef, CommitOf(remoteRef, kind)));
            }
        }

        var inHistory = head == null
            ? new HashSet<string>(StringComparer.Ordinal)
            : await this.history.InHistoryAsync(head, found.Where(x => x.Commit != null).Select(x => x.Commit!), cancellationToken).ConfigureAwait(false);
        return [.. found.Select(x => new ReleaseRef(x.Version, x.Kind, x.Ref.Name, x.Ref.ObjectId, x.Commit, null, x.Commit != null && inHistory.Contains(x.Commit)))];
    }

    /// <inheritdoc/>
    public async Task<RemoteVersionState> CheckRemoteAsync(NuGetVersion version, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(version);
        await this.RequireGitAsync(cancellationToken).ConfigureAwait(false);
        var refs = await this.LsRemoteAsync(this.naming.ListPatterns(), cancellationToken).ConfigureAwait(false);
        var tag = this.Find(refs, version, ReleaseRefKind.Release, this.naming.TagRef(version));
        var marker = this.Find(refs, version, ReleaseRefKind.Pending, this.naming.MarkerRef(version));
        return new RemoteVersionState(
            tag?.Name,
            tag?.ObjectId,
            tag == null ? null : CommitOf(tag, ReleaseRefKind.Release),
            marker?.Name,
            marker?.ObjectId,
            marker == null ? null : CommitOf(marker, ReleaseRefKind.Pending));
    }

    /// <inheritdoc/>
    public async Task<ReserveResult> ReserveAsync(NuGetVersion version, string commit, MarkerTrailers trailers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(trailers);
        if (version.IsPrerelease)
        {
            throw new ArgumentException($"Only stable versions are reserved; {version} is a prerelease.", nameof(version));
        }

        if (!CommitSha.TryNormalize(commit, out var target))
        {
            throw new ArgumentException($"'{commit}' isn't a full commit name.", nameof(commit));
        }

        await this.RequireGitAsync(cancellationToken).ConfigureAwait(false);
        var markerRef = this.naming.MarkerRef(version);
        var objectId = await this.MakeTagAsync(target, this.naming.TagName(version), trailers.Format(MarkerTrailers.MarkerSubject(version.ToNormalizedString())), cancellationToken).ConfigureAwait(false);

        // Create-only: the empty value after ':' requires that the remote has no such ref.
        var (_, output, error) = await this.GitAsync(cancellationToken, [.. this.Push, $"--force-with-lease={markerRef}:", this.Remote, $"{objectId}:{markerRef}"]).ConfigureAwait(false);
        var status = PushPorcelain.Find(PushPorcelain.Parse(output), markerRef);
        if (status == null)
        {
            throw new ReleaseStoreException($"git push {this.naming.RemoteName} failed: {Failure(null, null, error)}");
        }

        if (status.Flag is not ('*' or '='))
        {
            // A race lost on the remote side (both pushers saw no ref) comes back as e.g. "[remote rejected] (reference
            // already exists)", worded differently per host: the remote's state, not the message, tells Taken.
            var existing = await this.ReadRemoteRefAsync(markerRef, cancellationToken).ConfigureAwait(false);
            if (status.IsTaken || (existing != null && !string.Equals(existing, objectId, StringComparison.OrdinalIgnoreCase)))
            {
                return new ReserveResult.Taken(existing);
            }

            return new ReserveResult.Refused(status.Reason);
        }

        // Read back: a host that hides the namespace from reads accepts the push, but no later run would see the marker.
        var remoteId = await this.ReadRemoteRefAsync(markerRef, cancellationToken).ConfigureAwait(false);
        if (remoteId == null)
        {
            await this.GitAsync(cancellationToken, [.. this.Push, $"--force-with-lease={markerRef}:{objectId}", this.Remote, ":" + markerRef]).ConfigureAwait(false);
            return new ReserveResult.Hidden();
        }

        if (!string.Equals(remoteId, objectId, StringComparison.OrdinalIgnoreCase))
        {
            return new ReserveResult.Taken(remoteId);
        }

        // Later steps of the same job see the marker without fetching.
        var (exitCode, _, updateError) = await this.GitAsync(cancellationToken, "update-ref", markerRef, objectId).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new ReleaseStoreException($"git update-ref {markerRef} failed: {updateError.Trim()}");
        }

        return status.Flag == '*' ? new ReserveResult.Created(objectId) : new ReserveResult.AlreadyOurs(objectId);
    }

    /// <inheritdoc/>
    public async Task<CompleteResult> CompleteAsync(NuGetVersion version, RunIdentity? run, string? markerId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(version);
        await this.RequireGitAsync(cancellationToken).ConfigureAwait(false);
        var expected = string.IsNullOrWhiteSpace(markerId) ? null : markerId.Trim();

        // A second round only follows a push (or a fetch) that failed, with the remote read again: another run may
        // have completed the release, or moved the tag or the marker, in between.
        for (var round = 0; ; round++)
        {
            var retry = round == 0;
            var state = await this.CheckRemoteAsync(version, cancellationToken).ConfigureAwait(false);
            if (!state.HasTag && !state.HasMarker)
            {
                await this.DeleteLocalRefAsync(this.naming.MarkerRef(version), cancellationToken).ConfigureAwait(false);
                return new CompleteResult.MarkerMissing();
            }

            // Only refs the remote has are fetched; one deleted since the listing fails the fetch, so the remote is read again.
            try
            {
                await this.FetchAsync([state.TagRef, state.MarkerRef], cancellationToken).ConfigureAwait(false);
            }
            catch (ReleaseStoreException) when (retry)
            {
                continue;
            }

            if (state.HasTag)
            {
                var tagCommit = await this.PeelAsync(state.TagRef!, cancellationToken).ConfigureAwait(false) ?? state.TagCommit;
                if (!state.HasMarker)
                {
                    await this.DeleteLocalRefAsync(this.naming.MarkerRef(version), cancellationToken).ConfigureAwait(false);
                    var tagRun = (await this.ReadTrailersAsync(state.TagRef!, cancellationToken).ConfigureAwait(false))?.Run;
                    return new CompleteResult.AlreadyCompleted(tagRun, run?.SameRun(tagRun));
                }

                var markerCommit = await this.PeelAsync(state.MarkerRef!, cancellationToken).ConfigureAwait(false) ?? state.MarkerCommit;
                if (tagCommit == null || !string.Equals(tagCommit, markerCommit, StringComparison.Ordinal))
                {
                    return new CompleteResult.TagElsewhere(tagCommit);
                }

                // An interrupted completion: the tag is there, the marker is left.
                var leftWarning = await this.DeleteMarkerAsync(state.MarkerRef!, state.MarkerObjectId!, cancellationToken).ConfigureAwait(false);
                return new CompleteResult.Completed(state.TagObjectId!, false, false, leftWarning);
            }

            var markerRef = state.MarkerRef!;
            var currentId = await this.ResolveLocalAsync(markerRef, cancellationToken).ConfigureAwait(false) ?? state.MarkerObjectId!;
            var commit = await this.PeelAsync(markerRef, cancellationToken).ConfigureAwait(false)
                ?? throw new ReleaseStoreException($"The marker {markerRef} on {this.naming.RemoteName} doesn't point to a commit.");
            var trailers = await this.ReadTrailersAsync(markerRef, cancellationToken).ConfigureAwait(false);
            if (NotOursToComplete(trailers, currentId, run, expected) is { } reason)
            {
                return new CompleteResult.NotOurs(reason);
            }

            var tagRef = this.naming.TagRef(version);
            var normalized = version.ToNormalizedString();
            var tagId = await this.MakeTagAsync(commit, this.naming.TagName(version), trailers?.Format(normalized) ?? normalized + "\n", cancellationToken).ConfigureAwait(false);

            string? atomicFailure = null;
            if (this.atomicComplete != false)
            {
                var (_, output, error) = await this.GitAsync(
                    cancellationToken,
                    [.. this.Push, "--atomic", $"--force-with-lease={tagRef}:", $"--force-with-lease={markerRef}:{currentId}", this.Remote, $"{tagId}:{tagRef}", ":" + markerRef]).ConfigureAwait(false);
                if (error.Contains("does not support --atomic", StringComparison.Ordinal))
                {
                    this.atomicComplete = false;
                }
                else
                {
                    var statuses = PushPorcelain.Parse(output);
                    var tagStatus = PushPorcelain.Find(statuses, tagRef);
                    var markerStatus = PushPorcelain.Find(statuses, markerRef);
                    if (tagStatus?.Flag == '*' && markerStatus?.Flag == '-')
                    {
                        this.atomicComplete = true;
                        await this.GitAsync(cancellationToken, "update-ref", tagRef, tagId).ConfigureAwait(false);
                        await this.DeleteLocalRefAsync(markerRef, cancellationToken).ConfigureAwait(false);
                        return new CompleteResult.Completed(tagId, true, true, null);
                    }

                    // A rejected ref (e.g. "[remote rejected] (atomic transaction failed)" after another run's push
                    // won on the remote side) is decided again from the remote's state.
                    if (retry && (tagStatus?.Flag == '!' || markerStatus?.Flag == '!'))
                    {
                        continue;
                    }

                    atomicFailure = Failure(tagStatus, markerStatus, error);
                }
            }

            if (atomicFailure != null)
            {
                throw new ReleaseStoreException($"git push --atomic {this.naming.RemoteName} failed: {atomicFailure}");
            }

            // Without --atomic: the tag first (create-only), then the marker; a crash in between leaves both, which
            // readers count as released and a repeated call cleans up.
            var (_, tagOutput, tagError) = await this.GitAsync(cancellationToken, [.. this.Push, $"--force-with-lease={tagRef}:", this.Remote, $"{tagId}:{tagRef}"]).ConfigureAwait(false);
            var pushed = PushPorcelain.Find(PushPorcelain.Parse(tagOutput), tagRef);
            if (pushed?.Flag == '=')
            {
                var after = await this.CheckRemoteAsync(version, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(after.TagCommit, commit, StringComparison.Ordinal))
                {
                    return new CompleteResult.TagElsewhere(after.TagCommit);
                }
            }
            else if (pushed?.Flag != '*')
            {
                if (retry && pushed?.Flag == '!')
                {
                    continue;
                }

                throw new ReleaseStoreException($"git push {this.naming.RemoteName} failed: {Failure(pushed, null, tagError)}");
            }

            await this.GitAsync(cancellationToken, "update-ref", tagRef, tagId).ConfigureAwait(false);
            var warning = await this.DeleteMarkerAsync(markerRef, currentId, cancellationToken).ConfigureAwait(false);
            return new CompleteResult.Completed(tagId, false, true, warning);
        }
    }

    /// <inheritdoc/>
    public async Task<AbandonResult> AbandonAsync(NuGetVersion version, RunIdentity? run, string? markerId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(version);
        await this.RequireGitAsync(cancellationToken).ConfigureAwait(false);
        var state = await this.CheckRemoteAsync(version, cancellationToken).ConfigureAwait(false);
        if (!state.HasMarker)
        {
            await this.DeleteLocalRefAsync(this.naming.MarkerRef(version), cancellationToken).ConfigureAwait(false);
            return new AbandonResult.Missing();
        }

        var markerRef = state.MarkerRef!;
        try
        {
            await this.FetchAsync([markerRef], cancellationToken).ConfigureAwait(false);
        }
        catch (ReleaseStoreException)
        {
            // Deleted since the listing (e.g. by another vnr complete): read the remote again.
            if (!(await this.CheckRemoteAsync(version, cancellationToken).ConfigureAwait(false)).HasMarker)
            {
                await this.DeleteLocalRefAsync(markerRef, cancellationToken).ConfigureAwait(false);
                return new AbandonResult.Missing();
            }

            throw;
        }

        var objectId = await this.ResolveLocalAsync(markerRef, cancellationToken).ConfigureAwait(false) ?? state.MarkerObjectId!;
        var trailers = await this.ReadTrailersAsync(markerRef, cancellationToken).ConfigureAwait(false);
        if (NotOurs(trailers, objectId, run, markerId) is { } reason)
        {
            return new AbandonResult.NotOurs(reason);
        }

        var (_, output, error) = await this.GitAsync(cancellationToken, [.. this.Push, $"--force-with-lease={markerRef}:{objectId}", this.Remote, ":" + markerRef]).ConfigureAwait(false);
        var status = PushPorcelain.Find(PushPorcelain.Parse(output), markerRef);
        if (status?.Flag == '-')
        {
            await this.DeleteLocalRefAsync(markerRef, cancellationToken).ConfigureAwait(false);
            return new AbandonResult.Deleted();
        }

        var after = await this.CheckRemoteAsync(version, cancellationToken).ConfigureAwait(false);
        if (!after.HasMarker)
        {
            await this.DeleteLocalRefAsync(markerRef, cancellationToken).ConfigureAwait(false);
            return new AbandonResult.Missing();
        }

        return status?.IsTaken == true
            ? new AbandonResult.NotOurs($"{markerRef} changed on {this.naming.RemoteName} after vnr read it")
            : throw new ReleaseStoreException($"git push {this.naming.RemoteName} :{markerRef} failed: {Failure(status, null, error)}");
    }

    /// <summary>Parses the version that <c>git version</c> prints, e.g. <c>git version 2.47.1.windows.1</c>.</summary>
    /// <param name="output">The output.</param>
    /// <returns>The major and minor version, or <c>null</c>.</returns>
    internal static Version? ParseGitVersion(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var match = GitVersion().Match(output);
        if (match.Success
            && int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            && int.TryParse(match.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var minor))
        {
            return new Version(major, minor);
        }

        return null;
    }

    /// <summary>
    /// Describes why a push failed: the refs git gave a status other than success, then what git printed. When the host
    /// refused the whole push for lack of write access, git gives no status and names no remedy, so this does.
    /// </summary>
    /// <param name="first">A pushed ref's status, or <c>null</c>.</param>
    /// <param name="second">Another pushed ref's status, or <c>null</c>.</param>
    /// <param name="error">What git printed to standard error.</param>
    /// <returns>The description.</returns>
    internal static string Failure(PushRefStatus? first, PushRefStatus? second, string error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var reasons = new[] { first, second }
            .Where(x => x is { Succeeded: false })
            .Select(x => $"{x!.To} {x.Summary}")
            .ToList();
        var trimmed = error.Trim();
        if (trimmed.Length > 0)
        {
            reasons.Add(trimmed);
        }

        if (NoWriteAccess().IsMatch(trimmed))
        {
            reasons.Add("the job may not push to the repository (on GitHub Actions, give it permissions: contents: write)");
        }

        return reasons.Count == 0 ? "git printed no status for the refs" : string.Join("; ", reasons);
    }

    private static string? NotOurs(MarkerTrailers? trailers, string objectId, RunIdentity? run, string? markerId)
    {
        if (run == null && string.IsNullOrWhiteSpace(markerId))
        {
            return "vnr has no run identity (--run, or the CI system's) and no --marker to tell that it is this run's";
        }

        var markerRun = trailers?.Run;
        if (!string.Equals(markerRun, run?.Run, StringComparison.Ordinal))
        {
            return $"it was reserved by run {markerRun ?? "(none)"}, not {run?.Run ?? "(none)"}";
        }

        if (!string.IsNullOrWhiteSpace(markerId))
        {
            if (!string.Equals(objectId, markerId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return $"its object is {objectId}, not the --marker {markerId.Trim()}";
            }

            // An earlier attempt's marker, e.g. through the outputs of a job that "re-run failed jobs" didn't run again,
            // stays: that attempt may have published part of it.
            return trailers?.RunAttempt is { } reservedBy && run?.Attempt is { } current && reservedBy != current
                ? $"it was reserved by attempt {reservedBy.ToString(CultureInfo.InvariantCulture)}, not {current.ToString(CultureInfo.InvariantCulture)}"
                : null;
        }

        if (trailers?.RunAttempt is not { } markerAttempt || run?.Attempt is not { } attempt)
        {
            return "it or the run names no attempt, and without --marker vnr doesn't match on the run alone";
        }

        return markerAttempt == attempt ? null : $"it was reserved by attempt {markerAttempt}, not {attempt}";
    }

    private static string? NotOursToComplete(MarkerTrailers? trailers, string objectId, RunIdentity? run, string? markerId)
    {
        if (markerId != null)
        {
            return string.Equals(objectId, markerId, StringComparison.OrdinalIgnoreCase) ? null : $"its object is {objectId}, not the --marker {markerId}";
        }

        // Without --marker the run decides; a marker without a run, or a build without one, can't tell (choice C7).
        var markerRun = trailers?.Run;
        return run != null && markerRun != null && !string.Equals(markerRun, run.Run, StringComparison.Ordinal)
            ? $"it was reserved by run {markerRun}, not by this run ({run.Run})"
            : null;
    }

    private static string? CommitOf(RemoteRef remoteRef, ReleaseRefKind kind)
    {
        // A tag without a peeled line is lightweight, so its object is the commit; a marker without one is unknown.
        var commit = remoteRef.Peeled ?? (kind == ReleaseRefKind.Release ? remoteRef.ObjectId : null);
        return CommitSha.TryNormalize(commit, out var normalized) ? normalized : null;
    }

    private static string[] Lines(string output) =>
        Git.NormalizeNewLines(output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    [GeneratedRegex(@"(\d+)\.(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex GitVersion();

    [GeneratedRegex(@"returned error: 403|write access to repository not granted|permission to \S+ denied", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex NoWriteAccess();

    private RemoteRef? Find(IReadOnlyList<RemoteRef> refs, NuGetVersion version, ReleaseRefKind kind, string canonical)
    {
        RemoteRef? found = null;
        foreach (var remoteRef in refs)
        {
            if (this.naming.IsRefOf(remoteRef.Name, version, out var refKind) && refKind == kind)
            {
                if (remoteRef.Name == canonical)
                {
                    return remoteRef;
                }

                found ??= remoteRef;
            }
        }

        return found;
    }

    private Task<(int ExitCode, string Output, string Error)> GitAsync(CancellationToken cancellationToken, params string[] arguments) =>
        Processes.RunAsync("git", this.directory, this.environment, null, cancellationToken, arguments);

    private Task RequireGitAsync(CancellationToken cancellationToken) => this.gitCheck ??= this.CheckGitAsync(cancellationToken);

    private async Task CheckGitAsync(CancellationToken cancellationToken)
    {
        var (exitCode, output, error) = await this.GitAsync(cancellationToken, "version").ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new ReleaseStoreException($"vnr needs git {MinimumGitVersion} or later to keep release tags and pending markers, and git didn't run: {error.Trim()}");
        }

        if (ParseGitVersion(output) is not { } version || version < MinimumGitVersion)
        {
            throw new ReleaseStoreException($"vnr needs git {MinimumGitVersion} or later to keep release tags and pending markers, and found '{output.Trim()}': update git.");
        }
    }

    private async Task<IReadOnlyList<RemoteRef>> LsRemoteAsync(IEnumerable<string> patterns, CancellationToken cancellationToken)
    {
        var (exitCode, output, error) = await this.GitAsync(cancellationToken, ["ls-remote", this.Remote, .. patterns]).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new ReleaseStoreException($"git ls-remote {this.naming.RemoteName} failed: {error.Trim()}");
        }

        // Each ref with its object; an annotated tag is followed by its peeled commit, "<sha>\t<ref>^{}".
        var names = new List<string>();
        var objects = new Dictionary<string, string>(StringComparer.Ordinal);
        var peeled = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in Lines(output))
        {
            var tab = line.IndexOf('\t', StringComparison.Ordinal);
            if (tab <= 0)
            {
                continue;
            }

            var objectId = line[..tab].Trim().ToLowerInvariant();
            var name = line[(tab + 1)..].Trim();
            if (name.EndsWith(PeeledSuffix, StringComparison.Ordinal))
            {
                peeled[name[..^PeeledSuffix.Length]] = objectId;
            }
            else if (objects.TryAdd(name, objectId))
            {
                names.Add(name);
            }
        }

        return [.. names.Select(x => new RemoteRef(x, objects[x], peeled.GetValueOrDefault(x)))];
    }

    private async Task<string?> ReadRemoteRefAsync(string refName, CancellationToken cancellationToken)
    {
        var refs = await this.LsRemoteAsync([refName], cancellationToken).ConfigureAwait(false);
        return refs.FirstOrDefault(x => x.Name == refName)?.ObjectId;
    }

    private async Task FetchAsync(IEnumerable<string?> refs, CancellationToken cancellationToken)
    {
        var refspecs = refs.Where(x => x != null).Select(x => $"+{x}:{x}").ToArray();
        if (refspecs.Length == 0)
        {
            return;
        }

        var (exitCode, _, error) = await this.GitAsync(cancellationToken, [.. Fetch, this.Remote, .. refspecs]).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new ReleaseStoreException($"git fetch {this.naming.RemoteName} failed: {error.Trim()}");
        }
    }

    private async Task<string?> PeelAsync(string refName, CancellationToken cancellationToken)
    {
        var (exitCode, output, _) = await this.GitAsync(cancellationToken, "rev-parse", "--verify", "--quiet", refName + "^{commit}").ConfigureAwait(false);
        return exitCode == 0 && CommitSha.TryNormalize(output.Trim(), out var commit) ? commit : null;
    }

    private async Task<string?> ResolveLocalAsync(string refName, CancellationToken cancellationToken)
    {
        var (exitCode, output, _) = await this.GitAsync(cancellationToken, "rev-parse", "--verify", "--quiet", refName).ConfigureAwait(false);
        return exitCode == 0 && output.Trim() is { Length: > 0 } objectId ? objectId.ToLowerInvariant() : null;
    }

    private async Task<MarkerTrailers?> ReadTrailersAsync(string refName, CancellationToken cancellationToken)
    {
        var (exitCode, output, _) = await this.GitAsync(cancellationToken, "for-each-ref", "--format=%(objecttype)%00%(contents)", refName).ConfigureAwait(false);
        var fields = output.Split('\0', 2);
        return exitCode == 0 && fields.Length == 2 && fields[0].Trim() == "tag" ? MarkerTrailers.Parse(fields[1]) : null;
    }

    private async Task<string> MakeTagAsync(string commit, string tagName, string message, CancellationToken cancellationToken)
    {
        var tagger = await this.tagger.FormatAsync(this.ReadConfigAsync, cancellationToken).ConfigureAwait(false);
        var text = $"object {commit}\ntype commit\ntag {tagName}\ntagger {tagger}\n\n{message}";
        var (exitCode, output, error) = await Processes.RunAsync("git", this.directory, this.environment, text, cancellationToken, "mktag").ConfigureAwait(false);
        if (exitCode != 0 || output.Trim() is not { Length: > 0 } objectId)
        {
            throw new ReleaseStoreException($"git mktag failed for {tagName} at {commit}: {error.Trim()}");
        }

        return objectId.ToLowerInvariant();
    }

    private async Task<string?> ReadConfigAsync(string key, CancellationToken cancellationToken)
    {
        var (exitCode, output, _) = await this.GitAsync(cancellationToken, "config", "--get", key).ConfigureAwait(false);
        return exitCode == 0 ? output.Trim() : null;
    }

    private async Task<string?> DeleteMarkerAsync(string markerRef, string objectId, CancellationToken cancellationToken)
    {
        var (_, output, error) = await this.GitAsync(cancellationToken, [.. this.Push, $"--force-with-lease={markerRef}:{objectId}", this.Remote, ":" + markerRef]).ConfigureAwait(false);
        var status = PushPorcelain.Find(PushPorcelain.Parse(output), markerRef);
        if (status?.Flag == '-')
        {
            await this.DeleteLocalRefAsync(markerRef, cancellationToken).ConfigureAwait(false);
            return null;
        }

        return $"the release tag exists, but {markerRef} couldn't be deleted from {this.naming.RemoteName} ({Failure(status, null, error)}); it counts as released, and deleting it by hand is safe: git push {this.naming.RemoteName} :{markerRef}";
    }

    private async Task DeleteLocalRefAsync(string refName, CancellationToken cancellationToken) =>
        await this.GitAsync(cancellationToken, "update-ref", "-d", refName).ConfigureAwait(false);

    /// <summary>A ref the remote lists.</summary>
    /// <param name="Name">The full ref name.</param>
    /// <param name="ObjectId">Its object.</param>
    /// <param name="Peeled">The commit its <c>^{}</c> line gives, or <c>null</c>.</param>
    private sealed record RemoteRef(string Name, string ObjectId, string? Peeled);
}
