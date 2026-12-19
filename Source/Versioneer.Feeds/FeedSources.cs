// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedSources.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds;

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using NuGet.Versioning;
using Versioneer.Feeds.Sources;

/// <summary>The feed sources, and which ecosystems each one fits (ADR 0016).</summary>
public static class FeedSources
{
    /// <summary>The source type of git tags, read by <c>vnr</c> only.</summary>
    public const string Git = "git";

    /// <summary>The source type of a version list, read by <c>vnr</c> only.</summary>
    public const string File = "file";

    /// <summary>Gets the sources Versioneer can read.</summary>
    public static IReadOnlyList<IFeedSource> All { get; } = [new NuGetV3Source(), new NpmSource(), new CargoSparseSource()];

    /// <summary>Finds a source by type.</summary>
    /// <param name="type">The type, e.g. <c>npm</c>.</param>
    /// <returns>The source, or <c>null</c>.</returns>
    public static IFeedSource? Find(string? type) => All.FirstOrDefault(x => x.Type == type);

    /// <summary>Gets a value indicating whether versions from a source type may be imported into a package of an ecosystem.</summary>
    /// <param name="type">The source type.</param>
    /// <param name="ecosystem">The ecosystem, e.g. <c>nuget</c>.</param>
    /// <returns><c>true</c> if it fits: <c>git</c> and <c>file</c> fit every ecosystem.</returns>
    public static bool Fits(string type, string ecosystem) =>
        type is Git or File || (Find(type) is { } source && source.Ecosystems.Contains(ecosystem, StringComparer.OrdinalIgnoreCase));

    /// <summary>Gets the sources that fit an ecosystem.</summary>
    /// <param name="ecosystem">The ecosystem.</param>
    /// <returns>The sources.</returns>
    public static IReadOnlyList<IFeedSource> For(string ecosystem) => [.. All.Where(x => x.Ecosystems.Contains(ecosystem, StringComparer.OrdinalIgnoreCase))];

    /// <summary>
    /// Gets the name to store with an imported feed, so a feed has one identity: <c>null</c> when the name is the
    /// package's default name in the feed (NuGet ids compared ignoring case, Cargo names with <c>-</c> and <c>_</c> the
    /// same), else the name, trimmed.
    /// </summary>
    /// <param name="source">The source.</param>
    /// <param name="packageName">The package's name in Versioneer.</param>
    /// <param name="name">The name given, or <c>null</c>.</param>
    /// <returns>The name to store, or <c>null</c> for the default.</returns>
    public static string? StoredName(IFeedSource source, string packageName, string? name)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(packageName);
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var given = name.Trim();
        var standard = source.FeedName(packageName);
        var same = source.Type switch
        {
            "nuget-v3" => string.Equals(given, standard, StringComparison.OrdinalIgnoreCase),
            "cargo-sparse" => string.Equals(given.Replace('_', '-'), standard.Replace('_', '-'), StringComparison.OrdinalIgnoreCase),
            _ => given == standard,
        };
        return same ? null : given;
    }

    /// <summary>
    /// Orders versions highest first, those that don't parse last, so an import in several requests sets a package's
    /// missing line from its highest stable version: the first request has it (ADR 0016).
    /// </summary>
    /// <typeparam name="T">The item type.</typeparam>
    /// <param name="items">The items.</param>
    /// <param name="version">Gets an item's version.</param>
    /// <returns>The items, highest version first.</returns>
    public static IReadOnlyList<T> HighestFirst<T>(IEnumerable<T> items, Func<T, string> version)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(version);
        var ordered = items
            .Select(x => (Item: x, Parsed: NuGetVersion.TryParse(version(x), out var parsed) ? parsed : null))
            .OrderByDescending(x => x.Parsed != null)
            .ThenByDescending(x => x.Parsed)
            .Select(x => x.Item);
        return [.. ordered];
    }

    /// <summary>
    /// Gets a value indicating whether a name is <c>.</c> or <c>..</c>, which a URL would turn into a path step and
    /// so request something else. No registry has such a package, so sources answer them as not found.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <returns><c>true</c> for <c>.</c> and <c>..</c>.</returns>
    public static bool IsDotSegment(string name) => name.Trim() is "." or "..";

    /// <summary>
    /// Parses a feed URL: absolute http or https, with an optional <c>sparse+</c> prefix (Cargo's spelling), which is
    /// dropped. Without a URL, the source's public registry.
    /// </summary>
    /// <param name="source">The source.</param>
    /// <param name="url">The URL, or <c>null</c>.</param>
    /// <param name="uri">The URL.</param>
    /// <param name="error">Why it was rejected.</param>
    /// <returns><c>true</c> if valid.</returns>
    public static bool TryParseUrl(IFeedSource source, string? url, [NotNullWhen(true)] out Uri? uri, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(source);
        uri = null;
        if (string.IsNullOrWhiteSpace(url))
        {
            uri = source.DefaultUrl;
            error = null;
            return true;
        }

        var trimmed = url.Trim();
        if (trimmed.StartsWith("sparse+", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["sparse+".Length..];
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
        {
            error = $"'{url}' isn't a {source.Type} feed URL; give an absolute https URL, e.g. {source.DefaultUrl}.";
            return false;
        }

        // A URL is stored as the feed's identity and shown in logs, so it must not carry a secret.
        if (parsed.UserInfo.Length > 0 || parsed.Query.Length > 0 || parsed.Fragment.Length > 0)
        {
            error = $"The {source.Type} feed URL has credentials, a query or a fragment in it; feed URLs can't carry them (the URL is stored and logged). Give the URL without them.";
            return false;
        }

        // npm and Cargo append the name to the URL as a folder, so with or without a trailing '/' is one feed.
        if (source.Type is "npm" or "cargo-sparse" && !parsed.AbsolutePath.EndsWith('/'))
        {
            parsed = new UriBuilder(parsed) { Path = parsed.AbsolutePath + "/" }.Uri;
        }

        uri = parsed;
        error = null;
        return true;
    }
}
