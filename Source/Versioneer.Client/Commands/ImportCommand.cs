// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ImportCommand.cs" company="Sundews">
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
/// <c>vnr import</c> (plan §4.1, ADR 0016): reads versions where the credentials are (git tags, a version list, a
/// NuGet, npm or Cargo feed, with its credential from the environment, ADR 0018) and uploads only the list; or, with
/// <c>--fetch-on-server</c>, has the server read the feed. Imports are idempotent. Needs an admin token until accounts have maintainers (Phase 7).
/// </summary>
internal static class ImportCommand
{
    /// <summary>The most versions the server takes per request.</summary>
    public const int BatchSize = 5000;

    /// <summary>The problem code of a package the feed the server fetched doesn't know.</summary>
    private const string FeedPackageNotFound = "FeedPackageNotFound";

    // The server reads several documents per feed, each with up to its own timeout (30 s by default).
    private const double FetchOnServerTimeoutSeconds = 120;

    // A batch is up to 5000 versions, each one written to the database.
    private const double ImportTimeoutSeconds = 60;

    /// <summary>Runs the command.</summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code: 0, or <see cref="VersionCommands.NotFound"/> when the feed doesn't know the package.</returns>
    /// <exception cref="FormatException">An option is invalid.</exception>
    /// <exception cref="FeedException">The feed can't be read.</exception>
    public static async Task<int> RunAsync(CommandContext context, ImportOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);

        // The server reads the whole feed for --fetch-on-server, with its own timeout per request, so wait longer for it.
        // An upload of 5000 versions, or a feed the server reads itself, takes longer than an ordinary request.
        using var session = Session.Create(context, options.Server with { TimeoutSeconds = options.Server.TimeoutSeconds ?? (options.FetchOnServer ? FetchOnServerTimeoutSeconds : ImportTimeoutSeconds) });
        var package = session.Package(options.Package);
        var (type, location) = ImportSources.ParseFrom(options.From);
        var isFeed = type is not (FeedSources.Git or FeedSources.File);
        if (!isFeed && options.Name != null)
        {
            throw new FormatException($"--name is the package's name in a feed; {type} sources don't take it.");
        }

        if (type != FeedSources.Git && options.TagFormat != null)
        {
            throw new FormatException($"--tag-format is for git tags; {type} sources don't take it.");
        }

        // Fail before reading a whole feed when there is nowhere to send it.
        if (!options.DryRun)
        {
            _ = session.RequireClient;
        }

        if (options.FetchOnServer && (!isFeed || options.DryRun))
        {
            throw new FormatException(isFeed
                ? "--fetch-on-server and --dry-run can't be combined: the server fetches and imports in one step."
                : $"--fetch-on-server is for feeds; vnr reads {type} sources itself.");
        }

        ImportList list;
        if (isFeed)
        {
            var target = FeedImport.Resolve(type, location, package, options.Name);
            if (options.FetchOnServer)
            {
                // The server reads the feed with the credentials it stores (ADR 0018); vnr's own are never sent to it.
                var ignored = FeedImport.CredentialVariables.Where(x => !string.IsNullOrWhiteSpace(context.Environment(x))).ToList();
                if (ignored.Count > 0)
                {
                    session.Log($"vnr: {string.Join(" and ", ignored)} {(ignored.Count == 1 ? "is" : "are")} ignored with --fetch-on-server: the server reads the feed with its own credentials (vnr feed-credentials set).");
                }

                return await FetchOnServerAsync(session, package, target, cancellationToken).ConfigureAwait(false);
            }

            var credential = FeedImport.Credential(target, context.Environment);
            if (credential != null)
            {
                session.Log($"Reading {type}:{target.Url.AbsoluteUri} with the credential from {credential.From} ({credential.Credential.Scheme}, for {credential.Credential.Prefix} only).");
            }

            FeedReadResult read;
            try
            {
                read = await FeedImport.ReadAsync(target, context.Handler, credential?.Credential, cancellationToken).ConfigureAwait(false);
            }
            catch (FeedException exception) when (exception.Error == FeedError.Unauthorized)
            {
                throw new FeedException(FeedError.Unauthorized, $"{exception.Message} {FeedImport.UnauthorizedHint(target, credential)}", exception);
            }

            foreach (var warning in read.Warnings)
            {
                session.Log($"vnr: warning: {warning}");
            }

            if (!read.Found)
            {
                session.Log($"{target.Name} isn't on {type}:{target.Url.AbsoluteUri}; nothing to import.");
                return VersionCommands.NotFound;
            }

            list = new ImportList(target.ImportSource, FeedImport.ToImported(read), []);
            session.Log($"Found {list.Versions.Count} version(s) of {target.Name} in {type}:{target.Url.AbsoluteUri}.");
        }
        else
        {
            list = type == FeedSources.Git
                ? await ImportSources.ReadGitTagsAsync(context.WorkingDirectory, location, options.TagFormat ?? ImportSources.DefaultTagFormat, cancellationToken).ConfigureAwait(false)
                : ImportSources.ReadFile(context.FullPath(location));
            var source = list.Source.Url == null ? list.Source.Type : $"{list.Source.Type}:{list.Source.Url}";
            session.Log($"Found {list.Versions.Count} version(s) in {source}{(list.Ignored.Count == 0 ? string.Empty : $"; ignored {list.Ignored.Count} tag(s) that don't match {options.TagFormat ?? ImportSources.DefaultTagFormat}")}.");
        }

        if (options.DryRun)
        {
            foreach (var version in list.Versions)
            {
                context.Out.WriteLine(FeedImport.Describe(version));
            }

            session.Log($"Dry run: nothing was sent to the server.");
            return 0;
        }

        if (list.Versions.Count == 0)
        {
            session.Log("Nothing to import.");
            return 0;
        }

        var client = session.RequireClient;
        var results = new List<ImportResult>();
        foreach (var batch in FeedSources.HighestFirst(list.Versions, x => x.Version).Chunk(BatchSize))
        {
            results.Add(await client.ImportAsync(package, new ImportBody(list.Source, batch), cancellationToken).ConfigureAwait(false));
        }

        Report(session, package, results);
        return 0;
    }

    /// <summary>Has the server fetch the feed: the request has no versions.</summary>
    private static async Task<int> FetchOnServerAsync(Session session, string package, FeedTarget target, CancellationToken cancellationToken)
    {
        var client = session.RequireClient;
        ImportResult result;
        try
        {
            result = await client.ImportAsync(package, new ImportBody(target.ImportSource, null), cancellationToken, repeatable: false).ConfigureAwait(false);
        }
        catch (VersioneerApiException exception) when (exception.Code == FeedPackageNotFound)
        {
            session.Log($"{target.Name} isn't on {target.Source.Type}:{target.Url.AbsoluteUri} (the server looked): {exception.Message}");
            return VersionCommands.NotFound;
        }

        Report(session, package, [result]);
        return 0;
    }

    /// <summary>Prints the counts, the skipped versions, the server's warnings and the line.</summary>
    private static void Report(Session session, string package, IReadOnlyList<ImportResult> results)
    {
        var output = session.Context.Out;
        var skipped = results.SelectMany(x => x.Skipped).ToList();
        output.WriteLine($"{package}: imported {results.Sum(x => x.Imported)}, already known {results.Sum(x => x.AlreadyKnown)}, skipped {skipped.Count}.");
        foreach (var item in skipped)
        {
            output.WriteLine($"  skipped {item.Version}: {item.Reason}");
        }

        foreach (var warning in results.SelectMany(x => x.Warnings ?? []).Distinct(StringComparer.Ordinal))
        {
            session.Log($"vnr: warning: {warning}");
        }

        // Like the server's own chunks: four-part if any batch saw a four-part version.
        var last = results[^1];
        var suggested = results.Any(x => x.SuggestedScheme == "four-part") ? "four-part" : last.SuggestedScheme;
        output.WriteLine($"Current line: {last.Line ?? "(none yet: the package has no scheme, or no stable version fits it)"}. Suggested scheme: {suggested}.");
    }
}

/// <summary>The options of <c>vnr import</c>.</summary>
/// <param name="Server">The server options.</param>
/// <param name="From">The source: <c>git:&lt;remote&gt;</c>, <c>file:&lt;path&gt;</c>, or a feed, e.g. <c>nuget-v3[:&lt;url&gt;]</c>.</param>
/// <param name="Package">The package.</param>
/// <param name="TagFormat">The tag format for <c>git</c>.</param>
/// <param name="DryRun">Whether to only show what would be imported.</param>
/// <param name="Name">The package's name in the feed, if it differs.</param>
/// <param name="FetchOnServer">Whether the server fetches the feed instead of <c>vnr</c>.</param>
internal sealed record ImportOptions(ServerOptions Server, string From, string? Package = null, string? TagFormat = null, bool DryRun = false, string? Name = null, bool FetchOnServer = false);
