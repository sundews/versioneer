// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedFetchPolicy.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds.Http;

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

/// <summary>
/// What a <see cref="FeedClient"/> may fetch (ADR 0016). The server's policy has an allow-list of hosts and refuses
/// private addresses; <c>vnr</c>'s is permissive, because it runs where the developer's registries are.
/// </summary>
/// <param name="AllowedHosts">Hosts that may be fetched (<c>*.example.com</c> matches subdomains), or <c>null</c> for any.</param>
/// <param name="AllowPrivateAddresses">Whether hosts may resolve to loopback, private, link-local or other non-public addresses; http is only allowed for loopback addresses, and only then.</param>
/// <param name="Timeout">The timeout of each request.</param>
/// <param name="MaxResponseBytes">The largest response body read.</param>
/// <param name="UserAgent">The User-Agent sent.</param>
/// <param name="FollowRedirects">Whether redirects are followed (each one checked like the first request).</param>
/// <param name="AllowHttp">Whether plain http may be fetched from any host, as <c>vnr</c> does for internal registries; otherwise http only from loopback addresses with private addresses allowed.</param>
public sealed record FeedFetchPolicy(IReadOnlyList<string>? AllowedHosts, bool AllowPrivateAddresses, TimeSpan Timeout, long MaxResponseBytes, string UserAgent, bool FollowRedirects = true, bool AllowHttp = false)
{
    /// <summary>The most redirects followed for one request.</summary>
    public const int MaxRedirects = 5;

    /// <summary>Gets the public registries the public instance fetches from.</summary>
    public static IReadOnlyList<string> PublicRegistries { get; } = ["api.nuget.org", "registry.npmjs.org", "index.crates.io"];

    /// <summary>Gets a permissive policy, for <c>vnr</c>: any host and address, plain http, redirects followed.</summary>
    /// <param name="userAgent">The User-Agent.</param>
    /// <returns>The policy.</returns>
    public static FeedFetchPolicy Permissive(string userAgent) => new(null, true, TimeSpan.FromSeconds(100), 256L * 1024 * 1024, userAgent, AllowHttp: true);

    /// <summary>
    /// Gets a value indicating whether a URL may be fetched, before connecting (ADR 0016): https, or http to
    /// <c>localhost</c> or a loopback address when private addresses are allowed; and a host on the allow-list, when
    /// there is one. The addresses the host resolves to are checked when connecting.
    /// </summary>
    /// <param name="uri">The URL, the first one of a request or one it's redirected to.</param>
    /// <param name="reason">Why it isn't allowed.</param>
    /// <returns><c>true</c> if it may be fetched.</returns>
    public bool IsAllowed(Uri uri, [NotNullWhen(false)] out string? reason)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri)
        {
            reason = "only absolute URLs are fetched";
            return false;
        }

        var host = NetworkAddresses.NormalizeHost(uri.IdnHost);
        if (uri.Scheme == Uri.UriSchemeHttp && !this.AllowHttp)
        {
            if (!NetworkAddresses.IsLoopbackHost(host))
            {
                reason = "only https is fetched; http only from localhost or a loopback address";
                return false;
            }

            if (!this.AllowPrivateAddresses)
            {
                reason = "http is only fetched from loopback addresses, and private addresses aren't allowed";
                return false;
            }
        }
        else if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
        {
            reason = $"the scheme '{uri.Scheme}' isn't fetched, only https";
            return false;
        }

        if (!this.IsAllowedHost(host))
        {
            reason = $"the host '{host}' isn't on the allow-list ({string.Join(", ", this.AllowedHosts!)})";
            return false;
        }

        reason = null;
        return true;
    }

    /// <summary>Gets a value indicating whether a host is on the allow-list: exactly (ignoring case), or as a subdomain of a <c>*.</c> entry.</summary>
    /// <param name="host">The host.</param>
    /// <returns><c>true</c> if allowed, or if there is no allow-list.</returns>
    public bool IsAllowedHost(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (this.AllowedHosts == null)
        {
            return true;
        }

        var normalized = NetworkAddresses.NormalizeHost(host);
        if (normalized.Length == 0)
        {
            return false;
        }

        foreach (var entry in this.AllowedHosts)
        {
            var allowed = NetworkAddresses.NormalizeHost(entry ?? string.Empty);
            if (allowed.StartsWith("*.", StringComparison.Ordinal))
            {
                var suffix = allowed[1..];
                if (normalized.Length > suffix.Length && normalized.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (allowed.Length > 0 && normalized.Equals(allowed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
