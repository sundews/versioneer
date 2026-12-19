// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedSettings.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Feeds;

using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Versioneer.Feeds.Http;

/// <summary>What the server may fetch from feeds (<c>Versioneer:Feeds</c>, ADR 0016).</summary>
/// <param name="AllowedHosts">The hosts that may be fetched; <c>*.example.com</c> matches subdomains.</param>
/// <param name="AllowPrivateAddresses">Whether hosts may resolve to loopback, private or other non-public addresses, for internal registries.</param>
/// <param name="Timeout">The timeout of each request.</param>
/// <param name="MaxResponseBytes">The largest response read.</param>
internal sealed record FeedSettings(IReadOnlyList<string> AllowedHosts, bool AllowPrivateAddresses, TimeSpan Timeout, long MaxResponseBytes)
{
    /// <summary>The configuration section.</summary>
    public const string Section = "Versioneer:Feeds";

    /// <summary>The default timeout, in seconds.</summary>
    public const int DefaultTimeoutSeconds = 30;

    /// <summary>The default response limit, in megabytes: large npm packuments are tens of megabytes.</summary>
    public const int DefaultMaxResponseMegabytes = 32;

    private const int MaxTimeoutSeconds = 600;
    private const int MaxResponseMegabytesLimit = 1024;

    /// <summary>Reads the settings: hosts from <c>AllowedHosts:n</c> (default the public registries), <c>AllowPrivateAddresses</c>, <c>TimeoutSeconds</c> and <c>MaxResponseMegabytes</c>.</summary>
    /// <param name="configuration">The configuration.</param>
    /// <returns>The settings.</returns>
    /// <exception cref="InvalidOperationException">A value is invalid; the message names the key.</exception>
    public static FeedSettings From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(Section);
        var hosts = new List<string>();
        var allowedHosts = section.GetSection("AllowedHosts");
        if (!string.IsNullOrWhiteSpace(allowedHosts.Value))
        {
            throw new InvalidOperationException($"{Section}:AllowedHosts is a list: set {Section}:AllowedHosts:0, {Section}:AllowedHosts:1, … (Versioneer__Feeds__AllowedHosts__0 as an environment variable), not one value.");
        }

        foreach (var child in allowedHosts.GetChildren())
        {
            // An empty entry is skipped, e.g. a cleared field of a container template.
            var host = child.Value?.Trim();
            if (string.IsNullOrEmpty(host))
            {
                continue;
            }

            if (!IsHostPattern(host))
            {
                throw new InvalidOperationException($"{Section}:AllowedHosts:{child.Key}: '{host}' isn't a host name, e.g. registry.example.com or *.example.com.");
            }

            hosts.Add(host);
        }

        var allowPrivateAddresses = false;
        if (Value(section, "AllowPrivateAddresses") is { } privateText && !bool.TryParse(privateText, out allowPrivateAddresses))
        {
            throw new InvalidOperationException($"{Section}:AllowPrivateAddresses must be true or false.");
        }

        var timeoutSeconds = Number(section, "TimeoutSeconds", DefaultTimeoutSeconds, MaxTimeoutSeconds);
        var maxMegabytes = Number(section, "MaxResponseMegabytes", DefaultMaxResponseMegabytes, MaxResponseMegabytesLimit);
        return new FeedSettings(
            hosts.Count == 0 ? FeedFetchPolicy.PublicRegistries : hosts,
            allowPrivateAddresses,
            TimeSpan.FromSeconds(timeoutSeconds),
            maxMegabytes * 1024L * 1024L);
    }

    /// <summary>Gets the fetch policy: only the allowed hosts, over https (http only from loopback addresses, when private addresses are allowed), redirects checked like the first request.</summary>
    /// <param name="userAgent">The User-Agent.</param>
    /// <returns>The policy.</returns>
    public FeedFetchPolicy Policy(string userAgent) =>
        new(this.AllowedHosts, this.AllowPrivateAddresses, this.Timeout, this.MaxResponseBytes, userAgent, FollowRedirects: true, AllowHttp: false);

    /// <summary>Gets a value indicating whether a value is a host name, an IP address, or <c>*.</c> and a host name.</summary>
    private static bool IsHostPattern(string value)
    {
        var host = value.StartsWith("*.", StringComparison.Ordinal) ? value[2..] : value;
        if (host.Length == 0 || host.Contains('*', StringComparison.Ordinal))
        {
            return false;
        }

        var bare = host.StartsWith('[') && host.EndsWith(']') ? host[1..^1] : host;
        var kind = Uri.CheckHostName(bare);
        return value.StartsWith("*.", StringComparison.Ordinal) ? kind == UriHostNameType.Dns : kind != UriHostNameType.Unknown;
    }

    private static string? Value(IConfiguration section, string key) => string.IsNullOrWhiteSpace(section[key]) ? null : section[key]!.Trim();

    private static int Number(IConfiguration section, string key, int defaultValue, int max)
    {
        if (Value(section, key) is not { } text)
        {
            return defaultValue;
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < 1 || value > max)
        {
            throw new InvalidOperationException($"{Section}:{key} must be a whole number from 1 to {max.ToString(CultureInfo.InvariantCulture)}.");
        }

        return value;
    }
}
