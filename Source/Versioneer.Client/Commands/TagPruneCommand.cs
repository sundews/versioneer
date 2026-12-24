// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TagPruneCommand.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Versioneer.Client.Api;
using Versioneer.Client.Feeds;
using Versioneer.Client.ReleaseStore;
using Versioneer.Client.Runs;

/// <summary>
/// <c>vnr tag prune</c> (ADR 0024): settles the pending markers no run will complete. A marker beside its release tag is
/// a leftover and goes; for an old one the feed decides: with every package of the version there it becomes the release
/// tag, with none it is deleted, so the number is free again. Anything else is kept, with the reason.
/// <c>--version</c> completes a young marker too, but never deletes one: its run may be publishing, and a feed takes
/// time to list a new version. It is a dry run without <c>--apply</c>.
/// </summary>
internal static class TagPruneCommand
{
    /// <summary>
    /// How many days a marker is left alone by default: a job that waits for an approval, or a re-run of the failed
    /// jobs, still publishes the version its run reserved.
    /// </summary>
    public const int DefaultOlderThanDays = 7;

    private const string NoFeedReason = "without --feed vnr can't tell whether it was published";

    private enum Verdict
    {
        Keep,
        Complete,
        Delete,
    }

    /// <summary>Runs the command.</summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code: 0, or 1 when a marker couldn't be settled.</returns>
    /// <exception cref="FormatException">An option is invalid.</exception>
    /// <exception cref="ReleaseStoreException">The remote couldn't be read.</exception>
    /// <exception cref="IOException">The feed couldn't be read.</exception>
    public static async Task<int> RunAsync(CommandContext context, TagPruneOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        var olderThan = OlderThan(options.OlderThan);
        var only = Builds.OptionValue(options.Version) is { } text ? TagCommands.StableVersion(text, "--version") : null;
        using var session = Session.Create(context, options.Server);
        var releases = LocalReleases.Create(session, options.TagPattern, options.Remote);
        var naming = releases.Naming;
        var feed = Builds.OptionValue(options.Feed) is { } url ? NuGetFeed.ParseIndex(url) : null;
        var packages = feed == null ? [] : Packages(session, options.Packages);
        var refs = await releases.Store.InspectAsync(ReleaseSource.Remote, cancellationToken).ConfigureAwait(false);
        var markers = refs
            .Where(x => x is { Kind: ReleaseRefKind.Pending, IsTaken: true } && (only == null || VersionComparer.Version.Equals(x.Version, only)))
            .OrderByDescending(x => x.Version!, VersionComparer.Version)
            .ToList();
        if (markers.Count == 0)
        {
            session.Log(only == null
                ? $"No pending markers matching {naming.TagPattern} on {naming.RemoteName}: nothing to prune."
                : $"No pending marker of {only.ToNormalizedString()} on {naming.RemoteName}: nothing to prune.");
            return 0;
        }

        using var http = feed == null ? null : CreateHttp(context);
        var onFeed = feed == null ? null : new FeedVersions(new NuGetFeed(http!, feed), packages);

        // Everything is judged before anything is changed, so a feed that fails halfway changes nothing.
        var decisions = new List<(StoredRef Marker, Verdict Verdict, string Reason)>();
        foreach (var marker in markers)
        {
            var (verdict, reason) = await DecideAsync(marker, refs, onFeed, olderThan, only != null, context.Now(), cancellationToken).ConfigureAwait(false);
            decisions.Add((marker, verdict, reason));
        }

        if (onFeed?.WasRead == true && packages.Count == 1 && (options.Packages ?? []).All(x => Builds.OptionValue(x) == null))
        {
            session.Log($"Only {packages[0]} was looked up: name every package that is released with it with --packages, so a version of which only another one was published isn't deleted.");
        }

        var failed = false;
        foreach (var (marker, verdict, reason) in decisions)
        {
            var run = marker.Trailers?.Run is { } name ? $" (run {name})" : string.Empty;
            context.Out.WriteLine($"{marker.Version!.ToNormalizedString()}  {Name(verdict)}: {reason}{run}");
            if (options.Apply && verdict != Verdict.Keep)
            {
                failed |= !await ApplyAsync(session, releases, options, marker, verdict, cancellationToken).ConfigureAwait(false);
            }
        }

        if (!options.Apply)
        {
            var completes = decisions.Count(x => x.Verdict == Verdict.Complete);
            var deletes = decisions.Count(x => x.Verdict == Verdict.Delete);
            session.Log(completes + deletes == 0
                ? "Dry run: there is nothing to apply."
                : $"Dry run: --apply completes {TagCommands.Plural(completes, "marker")} and deletes {TagCommands.Plural(deletes, "marker")}.");
        }

        if (decisions.Any(x => x.Reason == NoFeedReason))
        {
            session.Log($"Pass --feed, e.g. https://api.nuget.org/v3/index.json, to find out what was published, or settle a version by hand: vnr complete --version <version> --publish-outcome success{TagCommands.OptionsText(options)} if it was, else git push {naming.RemoteName} :{naming.MarkerPrefix}{naming.TagPrefix}<version>.");
        }

        return failed ? 1 : 0;
    }

    private static async Task<(Verdict Verdict, string Reason)> DecideAsync(StoredRef marker, IReadOnlyList<StoredRef> refs, FeedVersions? feed, int days, bool byVersion, DateTime now, CancellationToken cancellationToken)
    {
        var tags = refs.Where(x => x is { Kind: ReleaseRefKind.Release, IsTaken: true } && VersionComparer.Version.Equals(x.Version, marker.Version)).ToList();
        if (tags.Count > 0)
        {
            return tags.TrueForAll(x => string.Equals(x.Commit, marker.Commit, StringComparison.Ordinal))
                ? (Verdict.Delete, $"it is released ({TagCommands.Shorten(tags[0].RefName)}), and the marker is a leftover")
                : (Verdict.Keep, $"{TagCommands.Shorten(tags[0].RefName)} is at {ReleaseBase.Short(tags[0].Commit!)} and the marker at {ReleaseBase.Short(marker.Commit!)}: find out which commit was published");
        }

        if (refs.FirstOrDefault(x => x is { Kind: ReleaseRefKind.Pending, IsTaken: true } && VersionComparer.Version.Equals(x.Version, marker.Version) && !string.Equals(x.Commit, marker.Commit, StringComparison.Ordinal)) is { } rival)
        {
            return (Verdict.Keep, $"{marker.RefName} is at {ReleaseBase.Short(marker.Commit!)} and {rival.RefName} at {ReleaseBase.Short(rival.Commit!)}: find out which commit was published, and delete the other marker");
        }

        // A marker that isn't an annotated tag only has its commit's time, which says nothing about its own age.
        var created = marker.ObjectType == "tag" ? marker.Created : null;
        var age = new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc)) - created;
        var young = days > 0 && !(age >= TimeSpan.FromDays(days));
        var ageText = created == null ? "its age is unknown" : $"it is {TagCommands.Age(created, now)} old, less than {TagCommands.Plural(days, "day")} (--older-than)";
        if (young && !byVersion)
        {
            return (Verdict.Keep, $"{ageText}, so its run may still publish it");
        }

        if (feed == null)
        {
            return (Verdict.Keep, NoFeedReason);
        }

        var (verdict, reason) = await feed.DecideAsync(marker.Version!, cancellationToken).ConfigureAwait(false);
        return young && verdict == Verdict.Delete
            ? (Verdict.Keep, $"{reason}, but {ageText}: its run may still publish it, or the feed doesn't list it yet; --older-than 0 deletes it anyway")
            : (verdict, reason);
    }

    private static async Task<bool> ApplyAsync(Session session, LocalReleases releases, TagOptions options, StoredRef marker, Verdict verdict, CancellationToken cancellationToken)
    {
        string? problem;
        try
        {
            // Both act on the very marker that was judged: a run that replaced it meanwhile keeps its own.
            problem = verdict == Verdict.Complete
                ? await CompleteAsync(session, releases, options, marker, cancellationToken).ConfigureAwait(false)
                : await DeleteAsync(session, releases, marker, cancellationToken).ConfigureAwait(false);
        }
        catch (ReleaseStoreException exception)
        {
            problem = exception.Message;
        }

        if (problem != null)
        {
            session.Log($"vnr: {marker.RefName} isn't settled: {problem}");
        }

        return problem == null;
    }

    private static async Task<string?> CompleteAsync(Session session, LocalReleases releases, TagOptions options, StoredRef marker, CancellationToken cancellationToken)
    {
        var version = marker.Version!;
        switch (await releases.Store.CompleteAsync(version, null, marker.ObjectId, cancellationToken).ConfigureAwait(false))
        {
            case CompleteResult.Completed done:
                session.Log($"Released {version.ToNormalizedString()}: created {releases.Naming.TagName(version)} on {releases.Naming.RemoteName} and deleted {marker.RefName}.");
                if (done.Warning != null)
                {
                    session.Log($"vnr: warning: {done.Warning}");
                }

                return null;
            case CompleteResult.AlreadyCompleted:
                session.Log($"{version.ToNormalizedString()} was completed meanwhile.");
                return null;
            case CompleteResult.NotOurs notOurs:
                return notOurs.Reason;
            case CompleteResult.TagElsewhere:
                return "its release tag was created at another commit meanwhile";
            case CompleteResult.MarkerMissing:
                return $"it was deleted meanwhile, although the version is published: vnr tag create {version.ToNormalizedString()} --commit {marker.Commit}{TagCommands.OptionsText(options)} creates its release tag";
            case var result:
                throw new InvalidOperationException($"Unknown result {result}.");
        }
    }

    private static async Task<string?> DeleteAsync(Session session, LocalReleases releases, StoredRef marker, CancellationToken cancellationToken)
    {
        var remote = releases.Naming.RemoteName;
        var run = marker.Trailers?.Run is { } name ? new RunIdentity(name, marker.Trailers.RunAttempt) : null;
        switch (await releases.Store.AbandonAsync(marker.Version!, run, marker.ObjectId, cancellationToken).ConfigureAwait(false))
        {
            case AbandonResult.Deleted:
                session.Log($"Deleted {marker.RefName} on {remote}. To bring it back: git push {remote} {marker.ObjectId}:{marker.RefName}");
                return null;
            case AbandonResult.Missing:
                session.Log($"{marker.RefName} was deleted meanwhile.");
                return null;
            case AbandonResult.NotOurs notOurs:
                return notOurs.Reason;
            case var result:
                throw new InvalidOperationException($"Unknown result {result}.");
        }
    }

    private static List<string> Packages(Session session, IReadOnlyList<string>? options)
    {
        var given = (options ?? []).Select(Builds.OptionValue).OfType<string>().ToList();
        if (given.Count == 0)
        {
            given.Add(session.Package(null));
        }

        var names = new List<string>();
        foreach (var package in given)
        {
            var (ecosystem, name) = VersioneerClient.ParsePackage(package);
            names.Add(ecosystem == "nuget" ? name : throw new FormatException($"--feed reads NuGet feeds, and {package} isn't a nuget package."));
        }

        return names;
    }

    private static int OlderThan(string? option)
    {
        if (Builds.OptionValue(option) is not { } text)
        {
            return DefaultOlderThanDays;
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var days) && days <= 36500
            ? days
            : throw new FormatException($"--older-than '{text}' isn't a number of days, e.g. 7.");
    }

    private static HttpClient CreateHttp(CommandContext context)
    {
        var http = context.Handler == null ? new HttpClient() : new HttpClient(context.Handler, false);
        http.Timeout = TimeSpan.FromSeconds(30);
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"vnr/{typeof(TagPruneCommand).Assembly.GetName().Version?.ToString(3) ?? "0"}");
        return http;
    }

    private static string Name(Verdict verdict) => verdict switch
    {
        Verdict.Complete => "complete",
        Verdict.Delete => "delete",
        _ => "keep",
    };

    /// <summary>What the feed has of the packages that are released together, read once per package and only when needed.</summary>
    private sealed class FeedVersions(NuGetFeed feed, IReadOnlyList<string> packages)
    {
        private Dictionary<string, IReadOnlyList<NuGetVersion>?>? versions;

        /// <summary>Gets a value indicating whether the feed was read.</summary>
        public bool WasRead => this.versions != null;

        /// <summary>Decides about a version from what the feed has.</summary>
        /// <param name="version">The version.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The verdict and its reason.</returns>
        public async Task<(Verdict Verdict, string Reason)> DecideAsync(NuGetVersion version, CancellationToken cancellationToken)
        {
            if (this.versions == null)
            {
                var read = new Dictionary<string, IReadOnlyList<NuGetVersion>?>(StringComparer.OrdinalIgnoreCase);
                foreach (var package in packages)
                {
                    read[package] = await feed.VersionsAsync(package, cancellationToken).ConfigureAwait(false);
                }

                this.versions = read;
            }

            // Prereleases don't count: 1.3.20-ci on the feed says nothing about 1.3.20.
            bool Has(IReadOnlyList<NuGetVersion> listed) => listed.Contains(version, VersionComparer.VersionRelease);
            var host = feed.Index.Host;
            var normalized = version.ToNormalizedString();
            var unknown = this.versions.Where(x => x.Value == null).Select(x => x.Key).ToList();
            var published = this.versions.Where(x => x.Value != null && Has(x.Value)).Select(x => x.Key).ToList();
            var missing = this.versions.Where(x => x.Value != null && !Has(x.Value)).Select(x => x.Key).ToList();
            if (published.Count == this.versions.Count)
            {
                return (Verdict.Complete, $"published: {host} has {normalized} of {string.Join(", ", published)}");
            }

            if (published.Count > 0)
            {
                return (Verdict.Keep, $"partly published: {host} has {normalized} of {string.Join(", ", published)}, but not of {string.Join(", ", missing.Concat(unknown))}; publish the rest or complete it by hand");
            }

            // A feed that doesn't know a package may be the wrong feed, or hide it: no proof that the number is free.
            return unknown.Count > 0
                ? (Verdict.Keep, $"{host} doesn't know {string.Join(", ", unknown)} at all: is it the right feed and package?")
                : (Verdict.Delete, $"not published: {host} has no {normalized} of {string.Join(", ", missing)}");
        }
    }
}

/// <summary>The options of <c>vnr tag prune</c>.</summary>
/// <param name="Server">The server options.</param>
/// <param name="Remote">The remote.</param>
/// <param name="TagPattern">The tag pattern.</param>
/// <param name="Feed">The NuGet v3 feed that tells whether a version was published.</param>
/// <param name="Packages">The packages that are released together; <c>package</c> in <c>versioneer.yml</c> by default.</param>
/// <param name="Version">The only version whose marker is settled, completed whatever its age, or blank for every marker.</param>
/// <param name="OlderThan">How many days old a marker must be; <see cref="TagPruneCommand.DefaultOlderThanDays"/> by default.</param>
/// <param name="Apply">Whether to do it, instead of saying what would be done.</param>
internal sealed record TagPruneOptions(
    ServerOptions Server,
    string? Remote = null,
    string? TagPattern = null,
    string? Feed = null,
    IReadOnlyList<string>? Packages = null,
    string? Version = null,
    string? OlderThan = null,
    bool Apply = false) : TagOptions(Server, Remote, TagPattern);
