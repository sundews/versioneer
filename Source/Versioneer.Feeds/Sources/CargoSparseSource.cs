// --------------------------------------------------------------------------------------------------------------------
// <copyright file="CargoSparseSource.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds.Sources;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Feeds.Http;

/// <summary>Cargo sparse indexes (crates.io and alternative registries): one JSON line per version (ADR 0016).</summary>
internal sealed partial class CargoSparseSource : IFeedSource
{
    /// <summary>The most spellings of a name tried, like Cargo's cap on its '-'/'_' combinations.</summary>
    internal const int MaxSpellings = 16;

    /// <inheritdoc/>
    public string Type => "cargo-sparse";

    /// <inheritdoc/>
    public Uri DefaultUrl { get; } = new("https://index.crates.io");

    /// <inheritdoc/>
    public IReadOnlyList<string> Ecosystems { get; } = ["semver", "cargo"];

    /// <inheritdoc/>
    public string FeedName(string packageName) => packageName;

    /// <inheritdoc/>
    public async Task<FeedReadResult> ReadAsync(FeedClient client, Uri feedUrl, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(feedUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        // A crate name is letters, digits, '-' and '_'; anything else (e.g. '..ab', which the index's sharding would
        // turn into a path step) is no crate, so nothing is requested.
        if (!CrateName().IsMatch(name))
        {
            return new FeedReadResult(this.Type, feedUrl, name, false, [], []);
        }

        // Cargo treats '-' and '_' as the same, and a crate is filed under its exact spelling, so a 404 is tried again
        // with the other spellings, as Cargo does: all separators swapped first, then the mixed ones, at most 16 in all.
        foreach (var candidate in Spellings(name))
        {
            var url = IndexFileUrl(feedUrl, candidate);
            var response = await client.GetAsync(url, null, cancellationToken).ConfigureAwait(false);
            if (response.NotFound)
            {
                continue;
            }

            var warnings = new List<string>();
            var versions = ParseIndexFile(url, response.Body, warnings);
            return new FeedReadResult(this.Type, feedUrl, candidate, true, versions, warnings);
        }

        return new FeedReadResult(this.Type, feedUrl, name, false, [], []);
    }

    /// <summary>Gets the spellings of a name to try: as given, with every separator swapped, then mixed ones.</summary>
    /// <param name="name">The name.</param>
    /// <returns>The spellings, each once, at most <see cref="MaxSpellings"/>.</returns>
    internal static IEnumerable<string> Spellings(string name)
    {
        yield return name;
        var positions = new List<int>();
        for (var i = 0; i < name.Length; i++)
        {
            if (name[i] is '-' or '_')
            {
                positions.Add(i);
            }
        }

        if (positions.Count == 0)
        {
            yield break;
        }

        var swapped = SwapSeparators(name);
        yield return swapped;
        var count = 2;
        var combinations = positions.Count >= 30 ? long.MaxValue : 1L << positions.Count;
        var buffer = name.ToCharArray();
        for (long mask = 0; mask < combinations && count < MaxSpellings; mask++)
        {
            for (var i = 0; i < positions.Count; i++)
            {
                buffer[positions[i]] = ((mask >> i) & 1) == 1 ? '_' : '-';
            }

            var spelling = new string(buffer);
            if (spelling != name && spelling != swapped)
            {
                count++;
                yield return spelling;
            }
        }
    }

    /// <summary>
    /// Gets the path of a crate's file in the index, relative to its root: <c>1/{n}</c>, <c>2/{n}</c>,
    /// <c>3/{first char}/{n}</c> or <c>{first two}/{next two}/{n}</c>, lower case.
    /// </summary>
    /// <param name="name">The crate's name.</param>
    /// <returns>The path, each segment escaped.</returns>
    internal static string IndexPath(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var lower = name.ToLowerInvariant();
        var file = Uri.EscapeDataString(lower);
        return lower.Length switch
        {
            1 => $"1/{file}",
            2 => $"2/{file}",
            3 => $"3/{Uri.EscapeDataString(lower[..1])}/{file}",
            _ => $"{Uri.EscapeDataString(lower[..2])}/{Uri.EscapeDataString(lower[2..4])}/{file}",
        };
    }

    /// <summary>Gets the URL of a crate's file in an index.</summary>
    /// <param name="indexUrl">The index root, with or without a trailing slash.</param>
    /// <param name="name">The crate's name.</param>
    /// <returns>The URL.</returns>
    internal static Uri IndexFileUrl(Uri indexUrl, string name)
    {
        ArgumentNullException.ThrowIfNull(indexUrl);
        var root = indexUrl.AbsolutePath.EndsWith('/') ? indexUrl : new UriBuilder(indexUrl) { Path = indexUrl.AbsolutePath + "/" }.Uri;
        return new Uri(root, IndexPath(name));
    }

    /// <summary>Parses a crate's index file: one JSON object per line, blank lines skipped.</summary>
    /// <param name="url">The file's URL, for messages.</param>
    /// <param name="body">The file.</param>
    /// <param name="warnings">Where warnings go.</param>
    /// <returns>The versions, each once, in the file's order.</returns>
    /// <exception cref="FeedException">A line isn't a JSON object with a <c>vers</c>.</exception>
    internal static List<FeedVersion> ParseIndexFile(Uri url, string body, List<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(warnings);
        var versions = new List<FeedVersion>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lineNumber = 0;
        foreach (var rawLine in body.Split('\n'))
        {
            lineNumber++;
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var version = ParseLine(url, lineNumber, line, warnings);
            if (seen.Add(version.Version))
            {
                versions.Add(version);
            }
        }

        return versions;
    }

    private static FeedVersion ParseLine(Uri url, int lineNumber, string line, List<string> warnings)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException exception)
        {
            throw new FeedException(FeedError.InvalidResponse, $"{url} line {lineNumber} isn't JSON: {exception.Message}", exception);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new FeedException(FeedError.InvalidResponse, $"{url} line {lineNumber} isn't a JSON object.");
            }

            if (!root.TryGetProperty("vers", out var vers) || vers.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(vers.GetString()))
            {
                throw new FeedException(FeedError.InvalidResponse, $"{url} line {lineNumber} has no \"vers\".");
            }

            var version = vers.GetString()!;
            var state = root.TryGetProperty("yanked", out var yanked) && yanked.ValueKind == JsonValueKind.True
                ? FeedVersionState.Yanked
                : FeedVersionState.Listed;
            DateTimeOffset? publishedAt = null;
            if (root.TryGetProperty("pubtime", out var pubtime) && pubtime.ValueKind != JsonValueKind.Null)
            {
                if (pubtime.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(pubtime.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                {
                    publishedAt = parsed;
                }
                else
                {
                    warnings.Add($"{url} line {lineNumber}: the publish time of {version} ({pubtime.GetRawText()}) isn't a time; it's left out.");
                }
            }

            return new FeedVersion(version, state, publishedAt);
        }
    }

    private static string SwapSeparators(string name) => string.Create(name.Length, name, static (span, source) =>
    {
        for (var i = 0; i < source.Length; i++)
        {
            span[i] = source[i] switch
            {
                '-' => '_',
                '_' => '-',
                var c => c,
            };
        }
    });

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex CrateName();
}
