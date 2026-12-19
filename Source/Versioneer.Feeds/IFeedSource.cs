// --------------------------------------------------------------------------------------------------------------------
// <copyright file="IFeedSource.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Feeds.Http;

/// <summary>
/// Reads a package's versions from one kind of registry (plan §4.1, ADR 0011, ADR 0016). Every request goes through
/// the <see cref="FeedClient"/>, so the server's fetch guard applies to sources too.
/// </summary>
public interface IFeedSource
{
    /// <summary>Gets the source type, e.g. <c>nuget-v3</c>.</summary>
    string Type { get; }

    /// <summary>Gets the public registry's URL, used when none is given.</summary>
    Uri DefaultUrl { get; }

    /// <summary>Gets the ecosystems whose packages this source can read, e.g. <c>nuget</c>.</summary>
    IReadOnlyList<string> Ecosystems { get; }

    /// <summary>Gets the package's name in this feed, for a package name in Versioneer (the default source name).</summary>
    /// <param name="packageName">The package's name in Versioneer.</param>
    /// <returns>The name in the feed.</returns>
    string FeedName(string packageName);

    /// <summary>Reads the versions of a package.</summary>
    /// <param name="client">The client every request goes through.</param>
    /// <param name="feedUrl">The feed's URL (see <see cref="FeedSources.TryParseUrl"/>).</param>
    /// <param name="name">The package's name in the feed.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The versions; <see cref="FeedReadResult.Found"/> is <c>false</c> for a package the feed doesn't know.</returns>
    /// <exception cref="FeedException">The feed can't be read: not allowed, unreachable, needs credentials, or answered something unexpected.</exception>
    Task<FeedReadResult> ReadAsync(FeedClient client, Uri feedUrl, string name, CancellationToken cancellationToken);
}
