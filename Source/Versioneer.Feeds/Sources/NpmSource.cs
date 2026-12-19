// --------------------------------------------------------------------------------------------------------------------
// <copyright file="NpmSource.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds.Sources;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Feeds.Http;

/// <summary>
/// npm registries (npmjs, GitHub Packages, Azure Artifacts, Verdaccio): the full packument (ADR 0016). Versions under
/// <c>versions</c> are listed (deprecated ones too); versions npm only remembers in <c>time</c>, or in
/// <c>time.unpublished.versions</c> for a package unpublished entirely, are unpublished: npm never allows them again.
/// </summary>
internal sealed class NpmSource : IFeedSource
{
    /// <summary>The Accept header: the full packument, not the abbreviated install format.</summary>
    private const string PackumentMediaType = "application/json";

    /// <summary>The key of <c>time</c> that says when the package was created.</summary>
    private const string CreatedKey = "created";

    /// <summary>The key of <c>time</c> that says when the package was last modified.</summary>
    private const string ModifiedKey = "modified";

    /// <summary>The key of <c>time</c> that describes a package unpublished entirely.</summary>
    private const string UnpublishedKey = "unpublished";

    /// <inheritdoc/>
    public string Type => "npm";

    /// <inheritdoc/>
    public Uri DefaultUrl { get; } = new("https://registry.npmjs.org");

    /// <inheritdoc/>
    public IReadOnlyList<string> Ecosystems { get; } = ["semver", "npm"];

    /// <inheritdoc/>
    public string FeedName(string packageName) => packageName;

    /// <inheritdoc/>
    public async Task<FeedReadResult> ReadAsync(FeedClient client, Uri feedUrl, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(feedUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (FeedSources.IsDotSegment(name))
        {
            return new FeedReadResult(this.Type, feedUrl, name, false, [], []);
        }

        var response = await client.GetAsync(PackumentUri(feedUrl, name), PackumentMediaType, cancellationToken).ConfigureAwait(false);
        if (response.NotFound)
        {
            return new FeedReadResult(this.Type, feedUrl, name, false, [], []);
        }

        var warnings = new List<string>();
        var versions = ReadPackument(response.Uri, response.Body, warnings);
        return new FeedReadResult(this.Type, feedUrl, name, true, versions, warnings);
    }

    /// <summary>
    /// Gets the packument's URL: the name appended to the registry's URL, which may have a path and may or may not end
    /// in <c>/</c>. A scoped name <c>@scope/name</c> is sent as <c>@scope%2fname</c>, as npm does.
    /// </summary>
    /// <param name="feedUrl">The registry's URL.</param>
    /// <param name="name">The package's name.</param>
    /// <returns>The URL.</returns>
    private static Uri PackumentUri(Uri feedUrl, string name)
    {
        var registry = feedUrl.GetLeftPart(UriPartial.Path);
        if (!registry.EndsWith('/'))
        {
            registry += "/";
        }

        var slash = name.IndexOf('/', StringComparison.Ordinal);
        var path = name.StartsWith('@') && slash > 1
            ? "@" + Uri.EscapeDataString(name[1..slash]) + "%2f" + Uri.EscapeDataString(name[(slash + 1)..])
            : Uri.EscapeDataString(name);
        return new Uri(registry + path, UriKind.Absolute);
    }

    /// <summary>Reads the versions of a packument.</summary>
    /// <param name="uri">The URL that answered, for messages.</param>
    /// <param name="body">The packument.</param>
    /// <param name="warnings">Receives the warnings.</param>
    /// <returns>The versions: those under <c>versions</c>, then those unpublished.</returns>
    /// <exception cref="FeedException">The body isn't a packument.</exception>
    private static List<FeedVersion> ReadPackument(Uri uri, string body, List<string> warnings)
    {
        using var document = Parse(uri, body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new FeedException(FeedError.InvalidResponse, $"{uri} didn't answer an npm packument: the answer isn't a JSON object.");
        }

        var listed = ObjectProperty(uri, root, "versions");
        var time = ObjectProperty(uri, root, "time");
        if (listed == null && time == null && !root.TryGetProperty("name", out _))
        {
            throw new FeedException(FeedError.InvalidResponse, $"{uri} didn't answer an npm packument: it has no name, versions or time.");
        }

        var versions = new List<FeedVersion>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (listed is { } listedVersions)
        {
            foreach (var property in listedVersions.EnumerateObject())
            {
                if (seen.Add(property.Name))
                {
                    versions.Add(new FeedVersion(property.Name, FeedVersionState.Listed, PublishedAt(uri, time, property.Name, warnings)));
                }
            }
        }

        if (time is not { } times)
        {
            return versions;
        }

        if (times.TryGetProperty(UnpublishedKey, out var unpublished)
            && unpublished.ValueKind == JsonValueKind.Object
            && unpublished.TryGetProperty("versions", out var unpublishedVersions)
            && unpublishedVersions.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in unpublishedVersions.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } version && seen.Add(version))
                {
                    versions.Add(new FeedVersion(version, FeedVersionState.Unpublished, PublishedAt(uri, time, version, warnings)));
                }
            }
        }

        foreach (var property in times.EnumerateObject())
        {
            if (property.Name is not (CreatedKey or ModifiedKey or UnpublishedKey)
                && property.Name.Length > 0
                && property.Value.ValueKind == JsonValueKind.String
                && seen.Add(property.Name))
            {
                versions.Add(new FeedVersion(property.Name, FeedVersionState.Unpublished, PublishedAt(uri, time, property.Name, warnings)));
            }
        }

        return versions;
    }

    /// <summary>Parses a body as JSON.</summary>
    /// <param name="uri">The URL that answered, for messages.</param>
    /// <param name="body">The body.</param>
    /// <returns>The document.</returns>
    /// <exception cref="FeedException">The body isn't JSON.</exception>
    private static JsonDocument Parse(Uri uri, string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException exception)
        {
            throw new FeedException(FeedError.InvalidResponse, $"{uri} didn't answer an npm packument: {exception.Message}", exception);
        }
    }

    /// <summary>Gets a property that must be an object when present.</summary>
    /// <param name="uri">The URL that answered, for messages.</param>
    /// <param name="parent">The object.</param>
    /// <param name="name">The property's name.</param>
    /// <returns>The object, or <c>null</c> if the property is missing or <c>null</c>.</returns>
    /// <exception cref="FeedException">The property isn't an object.</exception>
    private static JsonElement? ObjectProperty(Uri uri, JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.Object
            ? value
            : throw new FeedException(FeedError.InvalidResponse, $"{uri} didn't answer an npm packument: '{name}' isn't an object.");
    }

    /// <summary>Gets when a version was published: <c>time[version]</c>, an ISO 8601 time.</summary>
    /// <param name="uri">The URL that answered, for messages.</param>
    /// <param name="time">The packument's <c>time</c>, or <c>null</c>.</param>
    /// <param name="version">The version.</param>
    /// <param name="warnings">Receives a warning when the time isn't one.</param>
    /// <returns>The time, or <c>null</c> if the packument doesn't say.</returns>
    private static DateTimeOffset? PublishedAt(Uri uri, JsonElement? time, string version, List<string> warnings)
    {
        if (time is not { } times || !times.TryGetProperty(version, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            if (value.TryGetDateTimeOffset(out var publishedAt))
            {
                return publishedAt;
            }

            if (DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out publishedAt))
            {
                return publishedAt;
            }
        }

        warnings.Add($"{uri}: the publish time of {version} ({value.GetRawText()}) isn't a time; the version is read without one.");
        return null;
    }
}
