// --------------------------------------------------------------------------------------------------------------------
// <copyright file="GitReleaseStore.Inspect.cs" company="Sundews">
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

/// <content>What the <c>vnr tag</c> tools need from the store: every ref with its object, and a release tag made by hand.</content>
internal sealed partial class GitReleaseStore
{
    private const int InspectRounds = 2;

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, string>> LocalRefsAsync(CancellationToken cancellationToken)
    {
        await this.RequireGitAsync(cancellationToken).ConfigureAwait(false);

        // The refs SyncAsync's refspecs cover, whose * also crosses '/', unlike for-each-ref's: listed by namespace.
        var (exitCode, output, error) = await this.GitAsync(cancellationToken, "for-each-ref", "--format=%(refname) %(objectname)", ReleaseNaming.TagsNamespace.TrimEnd('/'), this.naming.MarkerPrefix.TrimEnd('/')).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new ReleaseStoreException($"git for-each-ref failed: {error.Trim()}");
        }

        var tags = ReleaseNaming.TagsNamespace + this.naming.TagPrefix;
        return Lines(output)
            .Select(x => x.Split(' ', 2))
            .Where(x => x.Length == 2 && (x[0].StartsWith(tags, StringComparison.Ordinal) || x[0].StartsWith(this.naming.MarkerPrefix, StringComparison.Ordinal)))
            .ToDictionary(x => x[0], x => x[1].ToLowerInvariant(), StringComparer.Ordinal);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<StoredRef>> InspectAsync(ReleaseSource source, CancellationToken cancellationToken)
    {
        await this.RequireGitAsync(cancellationToken).ConfigureAwait(false);
        if (source == ReleaseSource.Local)
        {
            var local = await this.LocalRefsAsync(cancellationToken).ConfigureAwait(false);
            return await this.ReadObjectsAsync([.. local.Where(x => this.naming.IsInPattern(x.Key)).Select(x => (x.Key, x.Value))], cancellationToken).ConfigureAwait(false);
        }

        // Later rounds only follow a fetch that failed or brought another object: a ref was deleted or replaced since
        // the listing.
        for (var round = 0; ; round++)
        {
            var remote = (await this.LsRemoteAsync(this.naming.ListPatterns(), cancellationToken).ConfigureAwait(false))
                .Where(x => this.naming.IsInPattern(x.Name))
                .Select(x => (x.Name, x.ObjectId))
                .ToList();
            var missing = await this.MissingAsync(remote, cancellationToken).ConfigureAwait(false);
            if (missing.Count > 0)
            {
                try
                {
                    await this.FetchObjectsAsync(missing, cancellationToken).ConfigureAwait(false);
                }
                catch (ReleaseStoreException) when (round < InspectRounds)
                {
                    continue;
                }

                missing = await this.MissingAsync(missing, cancellationToken).ConfigureAwait(false);
            }

            if (missing.Count == 0)
            {
                return await this.ReadObjectsAsync(remote, cancellationToken).ConfigureAwait(false);
            }

            if (round >= InspectRounds)
            {
                throw new ReleaseStoreException($"{missing[0].Name} keeps changing on {this.naming.RemoteName}: try again.");
            }
        }
    }

    /// <inheritdoc/>
    public async Task<CreateTagResult> CreateTagAsync(NuGetVersion version, string commit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (version.IsPrerelease)
        {
            throw new ArgumentException($"Only stable versions have release tags; {version} is a prerelease.", nameof(version));
        }

        if (!CommitSha.TryNormalize(commit, out var target))
        {
            throw new ArgumentException($"'{commit}' isn't a full commit name.", nameof(commit));
        }

        if (Taken(await this.CheckRemoteAsync(version, cancellationToken).ConfigureAwait(false)) is { } taken)
        {
            return taken;
        }

        var tagRef = this.naming.TagRef(version);
        string? tagId = null;
        if (await this.ResolveLocalAsync(tagRef, cancellationToken).ConfigureAwait(false) is { } localId)
        {
            var localCommit = await this.PeelAsync(tagRef, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(localCommit, target, StringComparison.Ordinal))
            {
                return new CreateTagResult.LocalDiffers(localCommit);
            }

            // The user's own annotated tag is pushed as it is, with its message and signature.
            var (_, type, _) = await this.GitAsync(cancellationToken, "cat-file", "-t", localId).ConfigureAwait(false);
            tagId = type.Trim() == "tag" ? localId : null;
        }

        tagId ??= await this.MakeTagAsync(target, this.naming.TagName(version), version.ToNormalizedString() + "\n", cancellationToken).ConfigureAwait(false);
        var (_, output, error) = await this.GitAsync(cancellationToken, [.. this.Push, $"--force-with-lease={tagRef}:", this.Remote, $"{tagId}:{tagRef}"]).ConfigureAwait(false);
        var status = PushPorcelain.Find(PushPorcelain.Parse(output), tagRef);
        var after = await this.CheckRemoteAsync(version, cancellationToken).ConfigureAwait(false);
        if (status?.Flag is not ('*' or '='))
        {
            return Taken(after)
                ?? throw new ReleaseStoreException($"git push {this.naming.RemoteName} failed: {Failure(status, null, error)}");
        }

        await this.GitAsync(cancellationToken, "update-ref", tagRef, tagId).ConfigureAwait(false);
        return new CreateTagResult.Created(tagId, after.MarkerRef);
    }

    [GeneratedRegex(@"^(?:tagger|committer) .*> (?<Time>\d+) [+-]\d{4}$", RegexOptions.CultureInvariant | RegexOptions.Multiline | RegexOptions.ExplicitCapture)]
    private static partial Regex ObjectTime();

    private static CreateTagResult? Taken(RemoteVersionState state)
    {
        if (state.HasTag)
        {
            return new CreateTagResult.Exists(state.TagRef!, state.TagCommit);
        }

        return state.HasMarker ? new CreateTagResult.Reserved(state.MarkerRef!) : null;
    }

    private static StoredRef Describe(ReleaseNaming naming, string refName, string objectId, GitObject? value, string? commit)
    {
        var kind = refName.StartsWith(ReleaseNaming.TagsNamespace, StringComparison.Ordinal) ? ReleaseRefKind.Release : ReleaseRefKind.Pending;
        var name = refName[(kind == ReleaseRefKind.Release ? ReleaseNaming.TagsNamespace : naming.MarkerPrefix).Length..];
        var version = naming.TryParseName(name, out var parsed) ? parsed : null;
        if (value == null)
        {
            return new StoredRef(refName, kind, version, objectId, "missing", commit, null, null);
        }

        // An object's headers end at its first empty line; the message follows.
        var end = value.Content.IndexOf("\n\n", StringComparison.Ordinal);
        var headers = end < 0 ? value.Content : value.Content[..end];
        var created = value.Type is "tag" or "commit"
            && ObjectTime().Match(headers) is { Success: true } match
            && long.TryParse(match.Groups["Time"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : (DateTimeOffset?)null;
        var trailers = value.Type == "tag" && end >= 0 ? MarkerTrailers.Parse(value.Content[(end + 2)..]) : null;
        return new StoredRef(refName, kind, version, objectId, value.Type, commit, created, trailers);
    }

    private async Task<List<(string Name, string ObjectId)>> MissingAsync(List<(string Name, string ObjectId)> refs, CancellationToken cancellationToken)
    {
        if (refs.Count == 0)
        {
            return [];
        }

        // In a partial clone git would fetch each missing object by itself, one connection per object, instead of
        // saying that it is missing (an older git doesn't know the variable, and is only slower).
        var withoutLazyFetch = new Dictionary<string, string>(this.environment, StringComparer.Ordinal) { ["GIT_NO_LAZY_FETCH"] = "1" };
        var (exitCode, output, error) = await Processes.RunAsync("git", this.directory, withoutLazyFetch, string.Concat(refs.Select(x => x.ObjectId + "\n")), cancellationToken, "cat-file", "--batch-check").ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new ReleaseStoreException($"git cat-file failed: {error.Trim()}");
        }

        var present = Lines(output).Where(x => !x.EndsWith(" missing", StringComparison.Ordinal)).Select(x => x.Split(' ')[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. refs.Where(x => !present.Contains(x.ObjectId))];
    }

    /// <summary>
    /// Fetches the objects of remote refs without creating, moving or deleting any local ref: the refspecs name no
    /// destination, <c>--refmap=</c> ignores the configured ones and <c>FETCH_HEAD</c> isn't written.
    /// </summary>
    private async Task FetchObjectsAsync(List<(string Name, string ObjectId)> refs, CancellationToken cancellationToken)
    {
        var (exitCode, _, error) = await this.GitWithInputAsync(string.Concat(refs.Select(x => x.Name + "\n")), cancellationToken, [.. Fetch, "--refmap=", "--no-write-fetch-head", "--stdin", this.Remote]).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new ReleaseStoreException($"git fetch {this.naming.RemoteName} failed: {error.Trim()}");
        }
    }

    private async Task<IReadOnlyList<StoredRef>> ReadObjectsAsync(List<(string Name, string ObjectId)> refs, CancellationToken cancellationToken)
    {
        if (refs.Count == 0)
        {
            return [];
        }

        // One git run per question, whatever the number of refs. A separator no object can hold splits the contents,
        // since their sizes are in bytes and the output is text.
        var separator = Guid.NewGuid().ToString("N");
        var (exitCode, output, error) = await this.GitWithInputAsync(string.Concat(refs.Select(x => x.ObjectId + "\n")), cancellationToken, "cat-file", $"--batch={separator} %(objectname) %(objecttype)").ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new ReleaseStoreException($"git cat-file failed: {error.Trim()}");
        }

        var objects = new Dictionary<string, GitObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in Git.NormalizeNewLines(output).Split(separator, StringSplitOptions.RemoveEmptyEntries))
        {
            var lineEnd = part.IndexOf('\n', StringComparison.Ordinal);
            var header = (lineEnd < 0 ? part : part[..lineEnd]).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (header.Length == 2)
            {
                objects[header[0]] = new GitObject(header[1], lineEnd < 0 ? string.Empty : part[(lineEnd + 1)..]);
            }
        }

        // One line per line asked, in its order: "<commit> commit <size>", or "<question> missing".
        (exitCode, output, error) = await this.GitWithInputAsync(string.Concat(refs.Select(x => x.ObjectId + "^{commit}\n")), cancellationToken, "cat-file", "--batch-check").ConfigureAwait(false);
        var commits = Lines(output);
        if (exitCode != 0 || commits.Length != refs.Count)
        {
            throw new ReleaseStoreException($"git cat-file --batch-check failed: {error.Trim()}");
        }

        var found = new List<StoredRef>(refs.Count);
        foreach (var ((name, objectId), answer) in refs.Zip(commits))
        {
            var commit = answer.Split(' ') is [var peeled, "commit", ..] && CommitSha.TryNormalize(peeled, out var normalized) ? normalized : null;
            found.Add(Describe(this.naming, name, objectId, objects.GetValueOrDefault(objectId), commit));
        }

        return found;
    }

    private Task<(int ExitCode, string Output, string Error)> GitWithInputAsync(string input, CancellationToken cancellationToken, params string[] arguments) =>
        Processes.RunAsync("git", this.directory, this.environment, input, cancellationToken, arguments);

    /// <summary>An object of the clone.</summary>
    /// <param name="Type">Its type, e.g. <c>tag</c>.</param>
    /// <param name="Content">Its content: the headers, an empty line and the message.</param>
    private sealed record GitObject(string Type, string Content);
}
