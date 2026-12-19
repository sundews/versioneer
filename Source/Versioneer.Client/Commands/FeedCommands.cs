// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedCommands.cs" company="Sundews">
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
using Versioneer.Client.Api;
using Versioneer.Client.Import;
using Versioneer.Feeds;

/// <summary>
/// <c>vnr feeds list|add|remove|sync</c> (ADR 0017): the feeds a package's versions are expected on. The server keeps
/// them as one list, so <c>add</c> and <c>remove</c> read it, change it and put it back. Changing and syncing need an
/// admin token.
/// </summary>
internal static class FeedCommands
{
    /// <summary>The problem code of a package the server doesn't have.</summary>
    private const string PackageNotFound = "PackageNotFound";

    // The server reads every expected feed, each with up to its own timeout (30 s by default).
    private const double SyncTimeoutSeconds = 120;

    /// <summary>Lists a package's expected feeds.</summary>
    /// <param name="context">The context.</param>
    /// <param name="server">The server options.</param>
    /// <param name="package">The package, or <c>null</c> for the one in <c>versioneer.yml</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> ListAsync(CommandContext context, ServerOptions server, string? package, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var session = Session.Create(context, server);
        var name = session.Package(package);
        var feeds = await session.RequireClient.ListFeedsAsync(name, cancellationToken).ConfigureAwait(false);
        Print(session, name, feeds);
        return 0;
    }

    /// <summary>
    /// Adds an expected feed, or replaces the stages of one the package has. The package is created if it doesn't
    /// exist, like <c>vnr import</c> does.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    /// <exception cref="FormatException">An option is invalid.</exception>
    public static async Task<int> AddAsync(CommandContext context, FeedOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        using var session = Session.Create(context, options.Server);
        var package = session.Package(options.Package);
        var feed = Resolve(options.From, package, options.Name);
        var stages = Stages(options.Stages);
        var client = session.RequireClient;
        IReadOnlyList<ExpectedFeedResponse> current;
        try
        {
            current = await client.ListFeedsAsync(package, cancellationToken).ConfigureAwait(false);
        }
        catch (VersioneerApiException exception) when (exception.Code == PackageNotFound)
        {
            // PUT creates the package.
            current = [];
        }

        var id = FeedId(feed);
        var replaced = current.Any(x => x.Feed == id);
        var feeds = current.Where(x => x.Feed != id).Select(ToBody).Append(new ExpectedFeedBody(feed.Type, feed.Url, feed.Name, stages)).ToList();
        var stored = await client.SetFeedsAsync(package, new ExpectedFeedsBody(feeds), cancellationToken).ConfigureAwait(false);
        session.Log($"{(replaced ? "Replaced" : "Added")} {id} ({DescribeStages(stages)}) for {package}.");
        Print(session, package, stored);
        return 0;
    }

    /// <summary>Removes an expected feed; one the package doesn't have is an error.</summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options (stages are ignored).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    /// <exception cref="FormatException">An option is invalid, or the package doesn't have the feed.</exception>
    public static async Task<int> RemoveAsync(CommandContext context, FeedOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        using var session = Session.Create(context, options.Server);
        var package = session.Package(options.Package);
        var id = FeedId(Resolve(options.From, package, options.Name));
        var client = session.RequireClient;
        var current = await client.ListFeedsAsync(package, cancellationToken).ConfigureAwait(false);
        if (current.All(x => x.Feed != id))
        {
            var known = current.Count == 0 ? "it has none" : $"it has {string.Join(", ", current.Select(x => x.Feed))}";
            throw new FormatException($"{id} isn't an expected feed of {package}; {known}.");
        }

        var stored = await client.SetFeedsAsync(package, new ExpectedFeedsBody([.. current.Where(x => x.Feed != id).Select(ToBody)]), cancellationToken).ConfigureAwait(false);
        session.Log($"Removed {id} from {package}.");
        Print(session, package, stored);
        return 0;
    }

    /// <summary>Has the server read every expected feed now and prints what each had.</summary>
    /// <param name="context">The context.</param>
    /// <param name="server">The server options.</param>
    /// <param name="package">The package, or <c>null</c> for the one in <c>versioneer.yml</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code: 0, or 1 when no feed could be read.</returns>
    public static async Task<int> SyncAsync(CommandContext context, ServerOptions server, string? package, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(server);

        // The server reads every feed before it answers.
        using var session = Session.Create(context, server with { TimeoutSeconds = server.TimeoutSeconds ?? SyncTimeoutSeconds });
        var name = session.Package(package);
        var result = await session.RequireClient.SyncFeedsAsync(name, cancellationToken).ConfigureAwait(false);
        if (result.Feeds.Count == 0)
        {
            session.Log($"{name} has no expected feeds; nothing to sync. Add one with vnr feeds add.");
            return 0;
        }

        var output = context.Out;
        foreach (var feed in result.Feeds)
        {
            output.WriteLine(Describe(feed));
        }

        output.WriteLine($"{name}: {result.Seen} allocation(s) now seen.");
        if (result.Feeds.All(x => x.Error != null))
        {
            session.Log($"vnr: no expected feed of {name} could be read.");
            return 1;
        }

        return 0;
    }

    /// <summary>
    /// Resolves <c>--from</c> and <c>--name</c> like <c>vnr import</c>, so the URL and name are the canonical ones the
    /// server stores; <c>git</c> and <c>file</c> sources aren't feeds.
    /// </summary>
    /// <param name="from">The <c>--from</c> option, e.g. <c>nuget-v3[:&lt;url&gt;]</c>.</param>
    /// <param name="package">The package.</param>
    /// <param name="name">The <c>--name</c> option, or <c>null</c>.</param>
    /// <returns>The feed: its type, canonical URL, and name when it isn't the package's.</returns>
    /// <exception cref="FormatException">It isn't a feed, doesn't fit the package, or the URL or name is invalid.</exception>
    public static ImportSource Resolve(string from, string package, string? name)
    {
        ArgumentNullException.ThrowIfNull(from);
        var type = ImportSources.SourceType(from);
        if (type is FeedSources.Git or FeedSources.File)
        {
            throw new FormatException($"A {type} source isn't a feed: it can only be imported (vnr import --from {type}:...). Use {string.Join(", ", FeedSources.All.Select(x => $"{x.Type}[:<url>]"))}.");
        }

        var (parsed, location) = ImportSources.ParseFrom(from);
        return FeedImport.Resolve(parsed, location, package, name).ImportSource;
    }

    /// <summary>Gets a feed's ID, <c>type:url</c> or <c>type:url#name</c>, as the server writes it.</summary>
    /// <param name="feed">The feed.</param>
    /// <returns>The ID.</returns>
    public static string FeedId(ImportSource feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        return feed.Name == null ? $"{feed.Type}:{feed.Url}" : $"{feed.Type}:{feed.Url}#{feed.Name}";
    }

    /// <summary>Describes a feed on one line: its ID and its stages.</summary>
    /// <param name="feed">The feed.</param>
    /// <returns>E.g. <c>nuget-v3:https://api.nuget.org/v3/index.json  all stages</c>.</returns>
    public static string Describe(ExpectedFeedResponse feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        return $"{feed.Feed}  {DescribeStages(feed.Stages)}";
    }

    /// <summary>Describes what a sync found on one feed.</summary>
    /// <param name="entry">The feed's entry.</param>
    /// <returns>E.g. <c>npm:https://registry.npmjs.org/: found, 12 version(s), 1 new</c>.</returns>
    public static string Describe(FeedSyncEntryResponse entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry switch
        {
            { Error: { } error } => $"{entry.Feed}: can't be read: {error}",
            { Found: false } => $"{entry.Feed}: doesn't have the package",
            _ => $"{entry.Feed}: found, {entry.Versions} version(s), {entry.Imported} new",
        };
    }

    /// <summary>Checks the <c>--stage</c> options: none means every stage.</summary>
    /// <param name="stages">The stages given.</param>
    /// <returns>The distinct stages, or <c>null</c> for every stage.</returns>
    /// <exception cref="FormatException">A stage is blank.</exception>
    public static IReadOnlyList<string>? Stages(IReadOnlyList<string>? stages)
    {
        if (stages == null || stages.Count == 0)
        {
            return null;
        }

        if (stages.Any(string.IsNullOrWhiteSpace))
        {
            throw new FormatException("--stage needs a stage's name, e.g. production; leave it out for every stage.");
        }

        return [.. stages.Select(x => x.Trim()).Distinct(StringComparer.Ordinal)];
    }

    private static string DescribeStages(IReadOnlyList<string>? stages) =>
        stages == null ? "all stages" : $"stages {string.Join(", ", stages)}";

    private static ExpectedFeedBody ToBody(ExpectedFeedResponse feed) => new(feed.Type, feed.Url, feed.Name, feed.Stages);

    private static void Print(Session session, string package, IReadOnlyList<ExpectedFeedResponse> feeds)
    {
        if (feeds.Count == 0)
        {
            session.Log($"{package} has no expected feeds.");
            return;
        }

        foreach (var feed in feeds)
        {
            session.Context.Out.WriteLine(Describe(feed));
        }
    }
}

/// <summary>The options of <c>vnr feeds add</c> and <c>vnr feeds remove</c>.</summary>
/// <param name="Server">The server options.</param>
/// <param name="From">The feed, like <c>vnr import --from</c>: e.g. <c>nuget-v3[:&lt;url&gt;]</c>.</param>
/// <param name="Package">The package, or <c>null</c> for the one in <c>versioneer.yml</c>.</param>
/// <param name="Name">The package's name in the feed, if it differs.</param>
/// <param name="Stages">The stages whose versions are expected on the feed; none for every stage (add only).</param>
internal sealed record FeedOptions(ServerOptions Server, string From, string? Package = null, string? Name = null, IReadOnlyList<string>? Stages = null);
