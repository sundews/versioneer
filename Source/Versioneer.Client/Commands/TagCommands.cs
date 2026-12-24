// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TagCommands.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Versioneer.Client.Output;
using Versioneer.Client.ReleaseStore;

/// <summary>
/// <c>vnr tag fetch</c>, <c>vnr tag list</c> and <c>vnr tag create</c> (ADR 0024): what people need to look at and mend the
/// release tags and pending markers outside a pipeline. They need no server, only the remote.
/// </summary>
internal static class TagCommands
{
    /// <summary>How many release tags <c>vnr tag list</c> shows by default.</summary>
    public const int DefaultCount = 20;

    /// <summary>The kind of a release tag in the output.</summary>
    public const string Released = "released";

    /// <summary>The kind of a pending marker in the output.</summary>
    public const string Pending = "pending";

    /// <summary>
    /// <c>vnr tag fetch</c>: the fetch <c>vnr prepare</c> does, which makes the local release tags and markers the
    /// remote's. It says what changed, and how to bring back a local tag it deleted or moved.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    /// <exception cref="ReleaseStoreException">git failed.</exception>
    public static async Task<int> FetchAsync(CommandContext context, TagOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        using var session = Session.Create(context, options.Server);
        var releases = LocalReleases.Create(session, options.TagPattern, options.Remote);
        var before = await releases.Store.LocalRefsAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await releases.Store.SyncAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ReleaseStoreException)
        {
            // git prunes before it updates, so a fetch that failed may have deleted tags already.
            WriteChanges(context, releases.Naming, before, await releases.Store.LocalRefsAsync(cancellationToken).ConfigureAwait(false));
            throw;
        }

        var after = await releases.Store.LocalRefsAsync(cancellationToken).ConfigureAwait(false);
        WriteChanges(context, releases.Naming, before, after);
        var markers = after.Keys.Count(x => !x.StartsWith(ReleaseNaming.TagsNamespace, StringComparison.Ordinal));
        session.Log($"The local release tags ({releases.Naming.TagPattern}) and pending markers are those of {releases.Naming.RemoteName}: {Plural(after.Count - markers, "tag")}, {Plural(markers, "marker")}.");
        return 0;
    }

    /// <summary>
    /// <c>vnr tag list</c>: the remote's release tags and pending markers, highest version first, with commit, age, run
    /// and whether HEAD's history has them; all markers, and the highest <c>--count</c> release tags. It changes no local ref.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    /// <exception cref="FormatException">An option is invalid.</exception>
    /// <exception cref="ReleaseStoreException">git failed.</exception>
    public static async Task<int> ListAsync(CommandContext context, TagListOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        var count = Count(options.Count);
        using var session = Session.Create(context, options.Server);
        var releases = LocalReleases.Create(session, options.TagPattern, options.Remote);
        var refs = await releases.Store.InspectAsync(options.Offline ? ReleaseSource.Local : ReleaseSource.Remote, cancellationToken).ConfigureAwait(false);
        var ordered = refs
            .Where(x => x.IsTaken)
            .OrderByDescending(x => x.Version!, VersionComparer.Version)
            .ThenBy(x => x.Kind)
            .ThenBy(x => x.RefName, StringComparer.Ordinal)
            .ToList();
        var tags = ordered.Count(x => x.Kind == ReleaseRefKind.Release);
        var shownTags = 0;
        var shown = ordered.Where(x => x.Kind == ReleaseRefKind.Pending || count == 0 || shownTags++ < count).ToList();

        // A shallow clone can't tell what is on HEAD's history.
        var head = await releases.History.IsShallowAsync(cancellationToken).ConfigureAwait(false) == false
            ? await releases.History.ResolveRevisionAsync("HEAD", cancellationToken).ConfigureAwait(false)
            : null;
        var inHead = head == null ? null : await releases.History.InHistoryAsync(head, shown.Select(x => x.Commit!), cancellationToken).ConfigureAwait(false);
        var now = context.Now();
        if (options.OutputFormats is { Count: > 0 } formats)
        {
            foreach (var entry in shown)
            {
                OutputFormats.Write(formats, options.OutputFile == null ? null : context.FullPath(options.OutputFile), OutputFormats.TagListNames, Values(entry, releases.Naming, inHead), context.Out);
            }
        }
        else if (shown.Count > 0)
        {
            WriteTable(context, [
                ["VERSION", "STATE", "COMMIT", "AGE", "ON HEAD", "RUN"],
                .. shown.Select(x => new[]
                {
                    x.Version!.ToNormalizedString(),
                    KindName(x.Kind),
                    ReleaseBase.Short(x.Commit!),
                    Age(x.Created, now),
                    inHead == null ? "?" : inHead.Contains(x.Commit!) ? "yes" : "no",
                    x.Trailers?.Run == null ? "-" : x.Trailers.RunAttempt is { } attempt ? $"{x.Trailers.Run} attempt {attempt.ToString(CultureInfo.InvariantCulture)}" : x.Trailers.Run,
                }),
            ]);
        }

        var markers = ordered.Count - tags;
        var hidden = ordered.Count - shown.Count;
        session.Log($"{Plural(tags, "release tag")} and {Plural(markers, "pending marker")} matching {releases.Naming.TagPattern} {(options.Offline ? "in the clone (--offline)" : $"on {releases.Naming.RemoteName}")}{(hidden > 0 ? $"; {Plural(hidden, "lower release tag")} {(hidden == 1 ? "isn't" : "aren't")} shown (--count 0 shows all)" : string.Empty)}.");
        if (refs.Count > ordered.Count)
        {
            session.Log($"{Plural(refs.Count - ordered.Count, "other ref")} matching the pattern {(refs.Count - ordered.Count == 1 ? "takes" : "take")} no version: see vnr tag check{OptionsText(options)}.");
        }

        return 0;
    }

    /// <summary>
    /// <c>vnr tag create</c>: the annotated release tag of a version released outside a pipeline, or of a package's
    /// history from before Versioneer. Create-only: a version with a release tag or a marker is never changed.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code: 0 also when the tag is at the commit already.</returns>
    /// <exception cref="FormatException">The version or commit is invalid, or the version is taken.</exception>
    /// <exception cref="ReleaseStoreException">git failed.</exception>
    public static async Task<int> CreateAsync(CommandContext context, TagCreateOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        var version = StableVersion(options.Version, "The version");
        using var session = Session.Create(context, options.Server);
        var releases = LocalReleases.Create(session, options.TagPattern, options.Remote);
        var naming = releases.Naming;
        var revision = Builds.OptionValue(options.Commit) ?? "HEAD";
        var commit = await releases.History.ResolveRevisionAsync(revision, cancellationToken).ConfigureAwait(false)
            ?? throw new FormatException($"--commit '{revision}' isn't a commit of this repository.");
        var normalized = version.ToNormalizedString();
        var tag = naming.TagName(version);
        switch (await releases.Store.CreateTagAsync(version, commit, cancellationToken).ConfigureAwait(false))
        {
            case CreateTagResult.Created created:
                session.Log($"Created {tag} ({ReleaseBase.Short(created.ObjectId)}) on {naming.RemoteName} at {ReleaseBase.Short(commit)}: {normalized} counts as released. To undo it: git push {naming.RemoteName} :{naming.TagRef(version)}");
                if (created.MarkerRef != null)
                {
                    session.Log($"vnr: warning: a run reserved {normalized} at the same time ({created.MarkerRef}): make sure that only one of the two publishes it.");
                }

                return 0;
            case CreateTagResult.Exists exists when string.Equals(exists.Commit, commit, StringComparison.Ordinal):
                session.Log($"{Shorten(exists.TagRef)} is on {naming.RemoteName} at {ReleaseBase.Short(commit)} already: nothing to do.");
                return 0;
            case CreateTagResult.Exists exists:
                throw new FormatException($"{Shorten(exists.TagRef)} is on {naming.RemoteName} already, at {(exists.Commit == null ? "another commit" : ReleaseBase.Short(exists.Commit))} and not at {ReleaseBase.Short(commit)}: release tags are never moved.");
            case CreateTagResult.Reserved reserved:
                throw new FormatException($"A run has reserved {normalized} ({reserved.MarkerRef} on {naming.RemoteName}). If it was published, complete it: vnr complete --version {normalized} --publish-outcome success{OptionsText(options)}");
            case CreateTagResult.LocalDiffers local:
                throw new FormatException($"This clone has its own {tag}, at {(local.Commit == null ? "no commit" : ReleaseBase.Short(local.Commit))} and not at {ReleaseBase.Short(commit)}, which {naming.RemoteName} doesn't have. Pass the commit you mean with --commit, or delete the local tag: git tag -d {tag}");
            case var result:
                throw new InvalidOperationException($"Unknown result {result}.");
        }
    }

    /// <summary>Parses a version that has a release tag.</summary>
    /// <param name="text">The version.</param>
    /// <param name="name">What it is, for the message.</param>
    /// <returns>The version, without metadata.</returns>
    /// <exception cref="FormatException">It isn't a version, or it is a prerelease.</exception>
    internal static NuGetVersion StableVersion(string? text, string name)
    {
        if (!NuGetVersion.TryParse(text?.Trim(), out var parsed))
        {
            throw new FormatException($"{name} '{text}' isn't a version, e.g. 1.3.20.");
        }

        return parsed.IsPrerelease
            ? throw new FormatException($"{name} {parsed.ToNormalizedString()} is a prerelease: only stable versions have release tags and pending markers.")
            : NuGetVersion.Parse(parsed.ToNormalizedString());
    }

    /// <summary>Shortens a ref for messages: a tag's name, or a marker's full ref.</summary>
    /// <param name="refName">The ref.</param>
    /// <returns>The name.</returns>
    internal static string Shorten(string refName) =>
        refName.StartsWith(ReleaseNaming.TagsNamespace, StringComparison.Ordinal) ? refName[ReleaseNaming.TagsNamespace.Length..] : refName;

    /// <summary>Gets the options a suggested command needs to see the same remote, tags and configuration.</summary>
    /// <param name="options">The options that were given.</param>
    /// <returns>The options, each after a space, or an empty string.</returns>
    internal static string OptionsText(TagOptions options)
    {
        var naming = Builds.OptionValue(options.Remote) is { } remote ? ReleaseNaming.Create(null, null, remote).RemoteName : null;
        return string.Concat(new[] { ("--remote", naming), ("--tag-pattern", Builds.OptionValue(options.TagPattern)), ("--config", Builds.OptionValue(options.Server.ConfigPath)) }
            .Where(x => x.Item2 != null)
            .Select(x => $" {x.Item1} \"{x.Item2}\""));
    }

    /// <summary>Describes an age, e.g. <c>3 d</c>.</summary>
    /// <param name="created">When it was created, or <c>null</c>.</param>
    /// <param name="now">The current time in UTC.</param>
    /// <returns>The age, or <c>?</c>.</returns>
    internal static string Age(DateTimeOffset? created, DateTime now)
    {
        if (created is not { } time)
        {
            return "?";
        }

        var age = new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc)) - time;
        return age switch
        {
            { TotalDays: >= 1 } => $"{((long)age.TotalDays).ToString(CultureInfo.InvariantCulture)} d",
            { TotalHours: >= 1 } => $"{((long)age.TotalHours).ToString(CultureInfo.InvariantCulture)} h",
            _ => $"{Math.Max(0, (long)age.TotalMinutes).ToString(CultureInfo.InvariantCulture)} min",
        };
    }

    /// <summary>Describes a count, e.g. <c>1 marker</c> or <c>2 markers</c>.</summary>
    /// <param name="count">The count.</param>
    /// <param name="noun">The noun in the singular.</param>
    /// <returns>The text.</returns>
    internal static string Plural(int count, string noun) => $"{count.ToString(CultureInfo.InvariantCulture)} {noun}{(count == 1 ? string.Empty : "s")}";

    private static void WriteChanges(CommandContext context, ReleaseNaming naming, IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
    {
        var added = after.Keys.Where(x => !before.ContainsKey(x)).ToList();
        foreach (var refName in added.Order(StringComparer.Ordinal))
        {
            context.Out.WriteLine($"new      {Shorten(refName)}");
        }

        foreach (var (refName, objectId) in before.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var isTag = refName.StartsWith(ReleaseNaming.TagsNamespace, StringComparison.Ordinal);
            if (!after.TryGetValue(refName, out var current))
            {
                context.Out.WriteLine($"deleted  {Shorten(refName)}{(isTag ? $" (not on {naming.RemoteName}; bring it back: git update-ref {refName} {objectId})" : string.Empty)}");
            }
            else if (current != objectId)
            {
                context.Out.WriteLine($"changed  {Shorten(refName)}{(isTag ? $" (it was {objectId})" : string.Empty)}");
            }
        }
    }

    private static int Count(string? option)
    {
        if (Builds.OptionValue(option) is not { } text)
        {
            return DefaultCount;
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            ? count
            : throw new FormatException($"--count '{text}' isn't a number, e.g. 20, or 0 for all.");
    }

    private static string KindName(ReleaseRefKind kind) => kind == ReleaseRefKind.Release ? Released : Pending;

    private static object?[] Values(StoredRef entry, ReleaseNaming naming, IReadOnlySet<string>? inHead) =>
    [
        entry.Version!.ToNormalizedString(),
        KindName(entry.Kind),
        entry.RefName[(entry.Kind == ReleaseRefKind.Release ? ReleaseNaming.TagsNamespace : naming.MarkerPrefix).Length..],
        entry.RefName,
        entry.ObjectId,
        entry.Commit,
        entry.Created?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) ?? string.Empty,
        inHead == null ? string.Empty : inHead.Contains(entry.Commit!) ? "true" : "false",
        entry.Trailers?.Run ?? string.Empty,
        entry.Trailers?.RunAttempt?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
        entry.Trailers?.Stage ?? string.Empty,
        "\"",
        Environment.NewLine,
    ];

    private static void WriteTable(CommandContext context, IReadOnlyList<string[]> rows)
    {
        var widths = Enumerable.Range(0, rows[0].Length).Select(x => rows.Max(row => row[x].Length)).ToArray();
        foreach (var row in rows)
        {
            context.Out.WriteLine(string.Join("  ", row.Select((x, i) => x.PadRight(widths[i]))).TrimEnd());
        }
    }
}

/// <summary>The options every <c>vnr tag</c> command has.</summary>
/// <param name="Server">The server options; only <c>--config</c> is used, as the commands call no server.</param>
/// <param name="Remote">The remote: <c>remote</c> in <c>versioneer.yml</c>, else <c>origin</c>, by default.</param>
/// <param name="TagPattern">The release tags and markers: <c>tagPattern</c> in <c>versioneer.yml</c>, else <c>v.*</c>, by default.</param>
internal record TagOptions(ServerOptions Server, string? Remote = null, string? TagPattern = null);

/// <summary>The options of <c>vnr tag list</c>.</summary>
/// <param name="Server">The server options.</param>
/// <param name="Remote">The remote.</param>
/// <param name="TagPattern">The tag pattern.</param>
/// <param name="Count">How many release tags are shown, 0 for all; <see cref="TagCommands.DefaultCount"/> by default.</param>
/// <param name="Offline">Whether the local refs are listed instead of the remote's.</param>
/// <param name="OutputFormats">spt-style output formats with <see cref="OutputFormats.TagListNames"/>, written once per entry.</param>
/// <param name="OutputFile">The file for <c>&gt;|format</c>.</param>
internal sealed record TagListOptions(
    ServerOptions Server,
    string? Remote = null,
    string? TagPattern = null,
    string? Count = null,
    bool Offline = false,
    IReadOnlyList<string>? OutputFormats = null,
    string? OutputFile = null) : TagOptions(Server, Remote, TagPattern);

/// <summary>The options of <c>vnr tag create</c>.</summary>
/// <param name="Server">The server options.</param>
/// <param name="Version">The version.</param>
/// <param name="Commit">The commit, a branch or another tag; <c>HEAD</c> by default.</param>
/// <param name="Remote">The remote.</param>
/// <param name="TagPattern">The tag pattern.</param>
internal sealed record TagCreateOptions(ServerOptions Server, string Version, string? Commit = null, string? Remote = null, string? TagPattern = null) : TagOptions(Server, Remote, TagPattern);
