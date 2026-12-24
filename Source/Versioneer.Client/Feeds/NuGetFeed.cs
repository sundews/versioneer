// --------------------------------------------------------------------------------------------------------------------
// <copyright file="NuGetFeed.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Feeds;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;

/// <summary>
/// Reads which versions of a package a NuGet v3 feed has, unlisted ones too, for <c>vnr tag prune --feed</c>: the
/// service index names the feed's <c>PackageBaseAddress/3.0.0</c>, whose <c>{id}/index.json</c> lists them. It signs in
/// to nothing, so the feed must be readable without credentials.
/// </summary>
internal sealed class NuGetFeed
{
    private const string PackageBaseAddress = "PackageBaseAddress/3.0.0";

    private readonly HttpClient http;
    private Uri? packages;

    /// <summary>Initializes a new instance of the <see cref="NuGetFeed"/> class.</summary>
    /// <param name="http">The HTTP client.</param>
    /// <param name="index">The feed's service index, e.g. <c>https://api.nuget.org/v3/index.json</c>.</param>
    public NuGetFeed(HttpClient http, Uri index)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(index);
        this.http = http;
        this.Index = index;
    }

    /// <summary>Gets the feed's service index.</summary>
    public Uri Index { get; }

    /// <summary>Parses <c>--feed</c>.</summary>
    /// <param name="feed">The option.</param>
    /// <returns>The service index.</returns>
    /// <exception cref="FormatException">It isn't an http(s) URL, or it holds credentials.</exception>
    public static Uri ParseIndex(string feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        if (!Uri.TryCreate(feed.Trim(), UriKind.Absolute, out var index) || index.Scheme is not ("https" or "http"))
        {
            throw new FormatException($"--feed '{feed}' isn't the URL of a NuGet v3 feed, e.g. https://api.nuget.org/v3/index.json.");
        }

        return index.UserInfo.Length == 0
            ? index
            : throw new FormatException("--feed holds a user name or password: vnr doesn't sign in to feeds. Use a feed that can be read without credentials.");
    }

    /// <summary>Gets the versions of a package on the feed.</summary>
    /// <param name="id">The package's ID.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The versions, or <c>null</c> when the feed doesn't know the package or lists nothing for it.</returns>
    /// <exception cref="IOException">The feed couldn't be read.</exception>
    public async Task<IReadOnlyList<NuGetVersion>?> VersionsAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        this.packages ??= await this.PackagesAsync(cancellationToken).ConfigureAwait(false);
        var uri = new Uri(this.packages, $"{Uri.EscapeDataString(id.ToLowerInvariant())}/index.json");
        using var document = await this.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        if (document == null)
        {
            return null;
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("versions", out var versions) || versions.ValueKind != JsonValueKind.Array)
        {
            throw new IOException($"The feed's answer from {uri} lists no versions.");
        }

        var found = new List<NuGetVersion>();
        foreach (var element in versions.EnumerateArray())
        {
            if (element.ValueKind == JsonValueKind.String && NuGetVersion.TryParse(element.GetString(), out var version))
            {
                found.Add(version);
            }
        }

        return found.Count == 0 ? null : found;
    }

    private static bool IsType(JsonElement resource, string type) =>
        resource.ValueKind == JsonValueKind.Object
        && resource.TryGetProperty("@type", out var value)
        && (value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == type)
            : value.ValueKind == JsonValueKind.String && value.GetString() == type);

    private async Task<Uri> PackagesAsync(CancellationToken cancellationToken)
    {
        using var document = await this.GetAsync(this.Index, cancellationToken).ConfigureAwait(false)
            ?? throw new IOException($"There is no feed at {this.Index} (404).");
        if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("resources", out var resources) && resources.ValueKind == JsonValueKind.Array)
        {
            foreach (var resource in resources.EnumerateArray().Where(x => IsType(x, PackageBaseAddress)))
            {
                if (resource.TryGetProperty("@id", out var id)
                    && id.ValueKind == JsonValueKind.String
                    && Uri.TryCreate(id.GetString()!.TrimEnd('/') + "/", UriKind.Absolute, out var address)
                    && (address.Scheme == "https" || address.Scheme == this.Index.Scheme))
                {
                    return address;
                }
            }
        }

        throw new IOException($"{this.Index} isn't the service index of a NuGet v3 feed: it names no {PackageBaseAddress}.");
    }

    private async Task<JsonDocument?> GetAsync(Uri uri, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await this.http.GetAsync(uri, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new IOException($"The feed refused {uri} ({(int)response.StatusCode}): vnr doesn't sign in to feeds, so --feed needs one that can be read without credentials.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new IOException($"The feed answered {uri} with {(int)response.StatusCode}.");
            }

            await using var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(content, default, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException exception)
        {
            throw new IOException($"The feed's answer from {uri} isn't JSON: {exception.Message}", exception);
        }
        catch (HttpRequestException exception)
        {
            throw new IOException($"The feed couldn't be reached at {uri}: {exception.Message}", exception);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"The feed didn't answer {uri} in time.", exception);
        }
    }
}
