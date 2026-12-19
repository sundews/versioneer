// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedWatcherSettings.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Feeds;

using System;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Versioneer.Feeds;
using Versioneer.Infrastructure.Feeds;

/// <summary>How the server watches expected feeds (<c>Versioneer:Feeds</c>, ADR 0017).</summary>
/// <param name="WorkerEnabled">Whether this instance runs the background worker (<c>Worker:Enabled</c>).</param>
/// <param name="PollInterval">How long the worker waits between rounds when it found less than a full batch (<c>Worker:PollSeconds</c>).</param>
/// <param name="DefaultExpectedFeeds">Whether a new package gets its ecosystem's default expected feed (<c>DefaultExpectedFeeds</c>).</param>
/// <param name="DefaultNuGetFeedUrl">The canonical URL of the default feed of a new <c>nuget</c> package (<c>DefaultNuGetFeedUrl</c>), nuget.org's unless set.</param>
internal sealed record FeedWatcherSettings(bool WorkerEnabled, TimeSpan PollInterval, bool DefaultExpectedFeeds, string DefaultNuGetFeedUrl)
{
    /// <summary>The default time between rounds, in seconds.</summary>
    public const int DefaultPollSeconds = 10;

    private const int MaxPollSeconds = 3600;

    /// <summary>Reads the settings.</summary>
    /// <param name="configuration">The configuration.</param>
    /// <returns>The settings.</returns>
    /// <exception cref="InvalidOperationException">A value is invalid; the message names the key.</exception>
    public static FeedWatcherSettings From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(FeedSettings.Section);
        var enabled = Flag(section, "Worker:Enabled", true);
        var defaults = Flag(section, "DefaultExpectedFeeds", true);
        var pollSeconds = DefaultPollSeconds;
        if (Value(section, "Worker:PollSeconds") is { } pollText
            && (!int.TryParse(pollText, NumberStyles.None, CultureInfo.InvariantCulture, out pollSeconds) || pollSeconds < 1 || pollSeconds > MaxPollSeconds))
        {
            throw new InvalidOperationException($"{FeedSettings.Section}:Worker:PollSeconds must be a whole number from 1 to {MaxPollSeconds.ToString(CultureInfo.InvariantCulture)}.");
        }

        var nuget = FeedSources.Find(ExpectedFeed.NuGetOrg.Type)!;
        if (!FeedSources.TryParseUrl(nuget, Value(section, "DefaultNuGetFeedUrl"), out var url, out var error))
        {
            throw new InvalidOperationException($"{FeedSettings.Section}:DefaultNuGetFeedUrl: {error}");
        }

        return new FeedWatcherSettings(enabled, TimeSpan.FromSeconds(pollSeconds), defaults, url.AbsoluteUri);
    }

    private static string? Value(IConfiguration section, string key) => string.IsNullOrWhiteSpace(section[key]) ? null : section[key]!.Trim();

    private static bool Flag(IConfiguration section, string key, bool defaultValue)
    {
        if (Value(section, key) is not { } text)
        {
            return defaultValue;
        }

        return bool.TryParse(text, out var value) ? value : throw new InvalidOperationException($"{FeedSettings.Section}:{key} must be true or false.");
    }
}
