// --------------------------------------------------------------------------------------------------------------------
// <copyright file="NuGetV3Source.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds.Sources;

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Versioneer.Feeds.Http;

/// <summary>NuGet v3 feeds (nuget.org, Azure Artifacts, GitHub Packages, MyGet, BaGet): the flat container for the versions, the registration for their states (ADR 0016).</summary>
internal sealed class NuGetV3Source : IFeedSource
{
    private const string JsonMediaType = "application/json";
    private const string PackageBaseAddressType = "PackageBaseAddress/3.0.0";
    private const string RegistrationsBaseUrlType = "RegistrationsBaseUrl";

    /// <summary>The registration types, most preferred first; any other <c>RegistrationsBaseUrl/*</c> comes after them.</summary>
    // A fixed order, so the choice doesn't depend on the order of the service index; other RegistrationsBaseUrl/* types come last.
    private static readonly string[] PreferredRegistrationTypes =
    [
        "RegistrationsBaseUrl/3.6.0",
        "RegistrationsBaseUrl/3.4.0",
        "RegistrationsBaseUrl",
        "RegistrationsBaseUrl/Versioned",
        "RegistrationsBaseUrl/3.0.0-rc",
        "RegistrationsBaseUrl/3.0.0-beta",
    ];

    /// <inheritdoc/>
    public string Type => "nuget-v3";

    /// <inheritdoc/>
    public Uri DefaultUrl { get; } = new("https://api.nuget.org/v3/index.json");

    /// <inheritdoc/>
    public IReadOnlyList<string> Ecosystems { get; } = ["nuget"];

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

        var id = name.ToLowerInvariant();
        var (packageBaseAddress, registrationBaseUrl) = await ReadServiceIndexAsync(client, feedUrl, cancellationToken).ConfigureAwait(false);

        var flatContainer = await client.GetAsync(PackageUri(packageBaseAddress, id), JsonMediaType, cancellationToken).ConfigureAwait(false);
        if (flatContainer.NotFound)
        {
            return new FeedReadResult(this.Type, feedUrl, name, false, [], []);
        }

        var versions = ParseFlatContainer(flatContainer);
        var warnings = new List<string>();
        IReadOnlyDictionary<NuGetVersion, (FeedVersionState State, DateTimeOffset? PublishedAt)> states;
        if (registrationBaseUrl == null)
        {
            warnings.Add($"{feedUrl} has no registration resource, so the versions of {name} are taken as listed, without publish times.");
            states = new Dictionary<NuGetVersion, (FeedVersionState, DateTimeOffset?)>();
        }
        else
        {
            states = await ReadRegistrationAsync(client, PackageUri(registrationBaseUrl, id), name, warnings, cancellationToken).ConfigureAwait(false);
        }

        var result = new List<FeedVersion>(versions.Count);
        foreach (var (text, version) in versions)
        {
            result.Add(version != null && states.TryGetValue(version, out var state)
                ? new FeedVersion(text, state.State, state.PublishedAt)
                : new FeedVersion(text, FeedVersionState.Listed, null));
        }

        // Every warning is about the registration, so with one the states aren't known.
        return new FeedReadResult(this.Type, feedUrl, name, true, result, warnings, warnings.Count == 0);
    }

    /// <summary>Reads the service index: the flat container's base address, and the registration's if there is one.</summary>
    private static async Task<(Uri PackageBaseAddress, Uri? RegistrationBaseUrl)> ReadServiceIndexAsync(FeedClient client, Uri feedUrl, CancellationToken cancellationToken)
    {
        var response = await client.GetAsync(feedUrl, JsonMediaType, cancellationToken).ConfigureAwait(false);
        if (response.NotFound)
        {
            throw new FeedException(FeedError.InvalidResponse, $"{feedUrl} answered not found; it isn't a NuGet v3 service index.");
        }

        Uri? packageBaseAddress = null;
        var registrations = new List<(int Rank, Uri Url)>();
        try
        {
            using var document = JsonDocument.Parse(response.Body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("resources", out var resources)
                || resources.ValueKind != JsonValueKind.Array)
            {
                throw new FeedException(FeedError.InvalidResponse, $"{feedUrl} isn't a NuGet v3 service index: it has no resources.");
            }

            foreach (var resource in resources.EnumerateArray())
            {
                if (resource.ValueKind != JsonValueKind.Object
                    || !resource.TryGetProperty("@id", out var idElement)
                    || idElement.ValueKind != JsonValueKind.String
                    || !TryResolve(response.Uri, idElement.GetString(), out var url))
                {
                    continue;
                }

                foreach (var type in ResourceTypes(resource))
                {
                    if (type == PackageBaseAddressType)
                    {
                        packageBaseAddress ??= url;
                    }
                    else if (RegistrationRank(type) is { } rank)
                    {
                        registrations.Add((rank, url));
                    }
                }
            }
        }
        catch (JsonException exception)
        {
            throw new FeedException(FeedError.InvalidResponse, $"{feedUrl} isn't a NuGet v3 service index: {exception.Message}", exception);
        }

        if (packageBaseAddress == null)
        {
            throw new FeedException(FeedError.InvalidResponse, $"{feedUrl} has no {PackageBaseAddressType} resource, so its versions can't be listed.");
        }

        Uri? registrationBaseUrl = null;
        var bestRank = int.MaxValue;
        foreach (var (rank, url) in registrations)
        {
            if (rank < bestRank)
            {
                bestRank = rank;
                registrationBaseUrl = url;
            }
        }

        return (packageBaseAddress, registrationBaseUrl);
    }

    /// <summary>Gets a resource's types: <c>@type</c> is a string, or (in some feeds) an array of them.</summary>
    private static IEnumerable<string> ResourceTypes(JsonElement resource)
    {
        if (!resource.TryGetProperty("@type", out var type))
        {
            yield break;
        }

        if (type.ValueKind == JsonValueKind.String)
        {
            yield return type.GetString()!;
        }
        else if (type.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in type.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    yield return item.GetString()!;
                }
            }
        }
    }

    /// <summary>Ranks a registration resource type: lower is preferred; <c>null</c> if it isn't one.</summary>
    private static int? RegistrationRank(string type)
    {
        var preferred = Array.IndexOf(PreferredRegistrationTypes, type);
        if (preferred >= 0)
        {
            return preferred;
        }

        return type == RegistrationsBaseUrlType || type.StartsWith(RegistrationsBaseUrlType + "/", StringComparison.Ordinal)
            ? PreferredRegistrationTypes.Length
            : null;
    }

    /// <summary>Parses the flat container's version list, keeping each version once, as written and in order.</summary>
    private static List<(string Text, NuGetVersion? Version)> ParseFlatContainer(FeedResponse response)
    {
        try
        {
            using var document = JsonDocument.Parse(response.Body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("versions", out var versions)
                || versions.ValueKind != JsonValueKind.Array)
            {
                throw new FeedException(FeedError.InvalidResponse, $"{response.Uri} isn't a NuGet flat container index: it has no versions.");
            }

            var result = new List<(string, NuGetVersion?)>();
            var seen = new HashSet<NuGetVersion>(VersionComparer.Default);
            var seenUnparsed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in versions.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    throw new FeedException(FeedError.InvalidResponse, $"{response.Uri} isn't a NuGet flat container index: a version isn't a string.");
                }

                var text = item.GetString()!.Trim();
                if (text.Length == 0)
                {
                    continue;
                }

                if (NuGetVersion.TryParse(text, out var version))
                {
                    if (seen.Add(version))
                    {
                        result.Add((text, version));
                    }
                }
                else if (seenUnparsed.Add(text))
                {
                    result.Add((text, null));
                }
            }

            return result;
        }
        catch (JsonException exception)
        {
            throw new FeedException(FeedError.InvalidResponse, $"{response.Uri} isn't a NuGet flat container index: {exception.Message}", exception);
        }
    }

    /// <summary>
    /// Reads the states and publish times from the registration, fetching pages that aren't inlined. A registration
    /// that can't be read gives no states and a warning: the versions are then listed, without publish times.
    /// </summary>
    private static async Task<IReadOnlyDictionary<NuGetVersion, (FeedVersionState State, DateTimeOffset? PublishedAt)>> ReadRegistrationAsync(
        FeedClient client,
        Uri registrationUrl,
        string name,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var states = new Dictionary<NuGetVersion, (FeedVersionState State, DateTimeOffset? PublishedAt)>(VersionComparer.Default);
        string reason;
        try
        {
            var index = await client.GetAsync(registrationUrl, JsonMediaType, cancellationToken).ConfigureAwait(false);
            if (index.NotFound)
            {
                reason = $"{registrationUrl} answered not found";
            }
            else
            {
                var pageUrls = new List<Uri>();
                using (var document = JsonDocument.Parse(index.Body))
                {
                    foreach (var page in Items(document.RootElement, index.Uri))
                    {
                        if (page.TryGetProperty("items", out var leaves) && leaves.ValueKind == JsonValueKind.Array)
                        {
                            ReadLeaves(leaves, states);
                        }
                        else if (page.TryGetProperty("@id", out var pageId) && pageId.ValueKind == JsonValueKind.String && TryResolve(index.Uri, pageId.GetString(), out var pageUrl))
                        {
                            pageUrls.Add(pageUrl);
                        }
                        else
                        {
                            throw new FormatException($"{index.Uri} has a page with neither items nor an @id.");
                        }
                    }
                }

                foreach (var pageUrl in pageUrls)
                {
                    var page = await client.GetAsync(pageUrl, JsonMediaType, cancellationToken).ConfigureAwait(false);
                    if (page.NotFound)
                    {
                        throw new FormatException($"its page {pageUrl} answered not found.");
                    }

                    using var pageDocument = JsonDocument.Parse(page.Body);
                    if (!pageDocument.RootElement.TryGetProperty("items", out var leaves) || leaves.ValueKind != JsonValueKind.Array)
                    {
                        throw new FormatException($"its page {page.Uri} has no items.");
                    }

                    ReadLeaves(leaves, states);
                }

                return states;
            }
        }
        catch (FeedException exception)
        {
            reason = exception.Message;
        }
        catch (JsonException exception)
        {
            reason = $"it isn't JSON: {exception.Message}";
        }
        catch (FormatException exception)
        {
            reason = exception.Message;
        }
        catch (InvalidOperationException exception)
        {
            reason = $"it isn't a registration: {exception.Message}";
        }

        warnings.Add($"The registration of {name} ({registrationUrl}) can't be read, so its versions are taken as listed, without publish times: {reason.TrimEnd('.')}.");
        return new Dictionary<NuGetVersion, (FeedVersionState, DateTimeOffset?)>();
    }

    /// <summary>Gets a registration index's pages.</summary>
    private static JsonElement.ArrayEnumerator Items(JsonElement root, Uri uri)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException($"{uri} isn't a registration index: it has no items.");
        }

        return items.EnumerateArray();
    }

    /// <summary>Reads the catalog entries of a registration page's leaves.</summary>
    private static void ReadLeaves(JsonElement leaves, Dictionary<NuGetVersion, (FeedVersionState State, DateTimeOffset? PublishedAt)> states)
    {
        foreach (var leaf in leaves.EnumerateArray())
        {
            if (leaf.ValueKind != JsonValueKind.Object
                || !leaf.TryGetProperty("catalogEntry", out var entry)
                || entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("version", out var versionElement)
                || versionElement.ValueKind != JsonValueKind.String
                || !NuGetVersion.TryParse(versionElement.GetString(), out var version))
            {
                continue;
            }

            var listed = !entry.TryGetProperty("listed", out var listedElement) || listedElement.ValueKind != JsonValueKind.False;
            DateTimeOffset? publishedAt = null;
            if (entry.TryGetProperty("published", out var publishedElement)
                && publishedElement.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(publishedElement.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var published))
            {
                // nuget.org marks unlisted versions by a publish time in 1900; an earlier date is no publish time.
                if (published.UtcDateTime.Year == 1900)
                {
                    listed = false;
                }
                else if (published.UtcDateTime.Year > 1900)
                {
                    publishedAt = published;
                }
            }

            states[version] = (listed ? FeedVersionState.Listed : FeedVersionState.Unlisted, publishedAt);
        }
    }

    /// <summary>Gets <c>{base}{id}/index.json</c>, whether or not the base ends in <c>/</c>.</summary>
    private static Uri PackageUri(Uri resourceBase, string id)
    {
        var text = resourceBase.AbsoluteUri;
        if (!text.EndsWith('/'))
        {
            text += "/";
        }

        return new Uri(text + Uri.EscapeDataString(id) + "/index.json");
    }

    /// <summary>Resolves a resource URL, absolute or relative to the document it's in; only http and https are taken.</summary>
    private static bool TryResolve(Uri baseUri, string? value, [NotNullWhen(true)] out Uri? url)
    {
        url = null;
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(baseUri, value.Trim(), out var resolved) || resolved.Scheme is not ("http" or "https"))
        {
            return false;
        }

        url = resolved;
        return true;
    }
}
