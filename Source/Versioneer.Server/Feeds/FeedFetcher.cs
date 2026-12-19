// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedFetcher.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Feeds;

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Domain.Management;
using Versioneer.Feeds;
using Versioneer.Feeds.Http;
using Versioneer.Infrastructure.Packages;

/// <summary>
/// Reads feeds for <c>versions:import</c> without versions (ADR 0016) and for the watcher (ADR 0017), through one guarded <see cref="FeedClient"/>:
/// only the allowed hosts, public addresses unless private ones are allowed, a timeout and a size limit. The client
/// sends the stored feed credentials (ADR 0018), loaded before each read.
/// </summary>
internal sealed class FeedFetcher : IDisposable
{
    private readonly FeedFetchPolicy policy;
    private readonly FeedClient client;
    private readonly FeedCredentialCache? credentials;

    /// <summary>Initializes a new instance of the <see cref="FeedFetcher"/> class.</summary>
    /// <param name="settings">What may be fetched.</param>
    /// <param name="credentials">The feed credentials to send, or <c>null</c> for none.</param>
    public FeedFetcher(FeedSettings settings, FeedCredentialCache? credentials)
    {
        ArgumentNullException.ThrowIfNull(settings);
        this.policy = settings.Policy(UserAgent);
        this.credentials = credentials;
        this.client = new FeedClient(this.policy, null, credentials);
    }

    /// <summary>Gets the User-Agent sent to registries: <c>Versioneer/&lt;version&gt;</c>.</summary>
    public static string UserAgent { get; } = "Versioneer/" + ProductVersion();

    /// <summary>
    /// Checks an import source against the package's ecosystem (ADR 0016): a known type that fits the ecosystem
    /// (<c>git</c> and <c>file</c> fit all; <c>pypi-simple</c>, <c>maven</c> and <c>oci</c> aren't supported yet),
    /// and for a feed an absolute http(s) URL, the public registry's when none is given.
    /// </summary>
    /// <param name="source">The source as sent.</param>
    /// <param name="ecosystem">The package's ecosystem, e.g. <c>nuget</c>.</param>
    /// <param name="packageName">The package's name, to tell a default feed name from a given one.</param>
    /// <returns>
    /// The feed source (<c>null</c> for <c>git</c> and <c>file</c>), and the import source in its canonical form: the
    /// URL written one way (the public registry's when none is given) and the name only when it isn't the default, so
    /// a feed has one identity however it was asked for.
    /// </returns>
    /// <exception cref="ManagementException">The source is invalid (<see cref="ManagementError.InvalidRequest"/>).</exception>
    public static (IFeedSource? Feed, ImportSource Source) Check(ImportSource source, string ecosystem, string packageName)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(ecosystem);
        ArgumentNullException.ThrowIfNull(packageName);
        if (!ImportSource.Types.Contains(source.Type))
        {
            throw new ManagementException(ManagementError.InvalidRequest, $"'{source.Type}' isn't a source type. Use one of {ImportSource.TypeList}.");
        }

        if (!FeedSources.Fits(source.Type, ecosystem))
        {
            if (FeedSources.Find(source.Type) == null)
            {
                throw new ManagementException(ManagementError.InvalidRequest, $"{source.Type} sources aren't supported yet. Use one of {Fitting(ecosystem)}.");
            }

            throw new ManagementException(ManagementError.InvalidRequest, $"A {source.Type} source can't be imported into a {ecosystem} package. Use one of {Fitting(ecosystem)}.");
        }

        var feed = FeedSources.Find(source.Type);
        if (feed == null)
        {
            return (null, source);
        }

        if (!FeedSources.TryParseUrl(feed, source.Url, out var url, out var error))
        {
            throw new ManagementException(ManagementError.InvalidRequest, error);
        }

        return (feed, source with { Url = url.AbsoluteUri, Name = FeedSources.StoredName(feed, packageName, source.Name) });
    }

    /// <summary>
    /// Reads a package's versions from a feed. The versions have their states and publish times when the feed
    /// says what they are; when it can't (a NuGet registration that failed), they have none, so states already
    /// imported are kept.
    /// </summary>
    /// <param name="feed">The feed source.</param>
    /// <param name="source">The import source, with its URL (see <see cref="Check"/>).</param>
    /// <param name="packageName">The package's name in Versioneer, the default name in the feed.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The versions and the warnings.</returns>
    /// <exception cref="ManagementException">
    /// The guard refuses the feed (<see cref="ManagementError.FeedNotAllowed"/>), it can't be read
    /// (<see cref="ManagementError.FeedUnavailable"/>), or it doesn't know the package (<see cref="ManagementError.FeedPackageNotFound"/>).
    /// </exception>
    public async Task<FeedFetchResult> FetchAsync(IFeedSource feed, ImportSource source, string packageName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageName);
        if (!FeedSources.TryParseUrl(feed, source.Url, out var url, out var error))
        {
            throw new ManagementException(ManagementError.InvalidRequest, error);
        }

        var name = string.IsNullOrWhiteSpace(source.Name) ? feed.FeedName(packageName) : source.Name.Trim();
        FeedReadResult result;
        try
        {
            result = await this.ReadFeedAsync(feed, url, name, cancellationToken).ConfigureAwait(false);
        }
        catch (FeedException exception)
        {
            throw new ManagementException(
                exception.Error == FeedError.NotAllowed ? ManagementError.FeedNotAllowed : ManagementError.FeedUnavailable,
                $"The {feed.Type} feed {url} can't be read for {name}: {exception.Message}");
        }

        if (!result.Found)
        {
            throw new ManagementException(ManagementError.FeedPackageNotFound, $"The {feed.Type} feed {url} has no package {name}.");
        }

        return new FeedFetchResult(ToImported(result), result.Warnings);
    }

    /// <summary>
    /// Reads a package's versions from a feed for the watcher (ADR 0017), saying what happened instead of throwing: a
    /// feed the guard refuses or that wants credentials can never be read, unlike one that is down for a while.
    /// </summary>
    /// <param name="feed">The feed source.</param>
    /// <param name="source">The import source, with its URL.</param>
    /// <param name="packageName">The package's name in Versioneer, the default name in the feed.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What was read.</returns>
    public async Task<FeedRead> ReadAsync(IFeedSource feed, ImportSource source, string packageName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageName);
        if (!FeedSources.TryParseUrl(feed, source.Url, out var url, out var error))
        {
            return new FeedRead(FeedReadOutcome.Refused, [], [], error);
        }

        var name = string.IsNullOrWhiteSpace(source.Name) ? feed.FeedName(packageName) : source.Name.Trim();
        try
        {
            var result = await this.ReadFeedAsync(feed, url, name, cancellationToken).ConfigureAwait(false);
            return result.Found
                ? new FeedRead(FeedReadOutcome.Read, ToImported(result), result.Warnings, null)
                : new FeedRead(FeedReadOutcome.NotFound, [], result.Warnings, null);
        }
        catch (FeedException exception)
        {
            var outcome = exception.Error is FeedError.NotAllowed or FeedError.Unauthorized ? FeedReadOutcome.Refused : FeedReadOutcome.Failed;
            return new FeedRead(outcome, [], [], $"The {feed.Type} feed {url} can't be read for {name}: {exception.Message}");
        }
    }

    /// <summary>Gets a value indicating whether the guard lets the server fetch a URL, checked before connecting: https (or loopback http when allowed) and a host on the allow-list.</summary>
    /// <param name="url">The URL.</param>
    /// <returns><c>true</c> if it may be fetched.</returns>
    public bool MayFetch(Uri url) => this.MayFetch(url, out _);

    /// <summary>Gets a value indicating whether the guard lets the server fetch a URL, checked before connecting, and if not, why.</summary>
    /// <param name="url">The URL.</param>
    /// <param name="reason">Why it may not be fetched.</param>
    /// <returns><c>true</c> if it may be fetched.</returns>
    public bool MayFetch(Uri url, [NotNullWhen(false)] out string? reason)
    {
        ArgumentNullException.ThrowIfNull(url);
        return this.policy.IsAllowed(url, out reason);
    }

    /// <inheritdoc/>
    public void Dispose() => this.client.Dispose();

    private static List<ImportedVersion> ToImported(FeedReadResult result) =>
        [.. result.Versions.Select(x => result.StatesKnown ? new ImportedVersion(x.Version, x.StateName, x.PublishedAt?.UtcDateTime) : new ImportedVersion(x.Version))];

    private static string Fitting(string ecosystem) =>
        string.Join(", ", FeedSources.For(ecosystem).Select(x => x.Type).Append(ImportSource.Git).Append(ImportSource.File));

    private static string ProductVersion()
    {
        var version = typeof(FeedFetcher).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(version))
        {
            return "unknown";
        }

        // Without the commit, which is build metadata.
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus > 0 ? version[..plus] : version;
    }

    private async Task<FeedReadResult> ReadFeedAsync(IFeedSource feed, Uri url, string name, CancellationToken cancellationToken)
    {
        if (this.credentials == null)
        {
            return await feed.ReadAsync(this.client, url, name, cancellationToken).ConfigureAwait(false);
        }

        await this.credentials.LoadAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await feed.ReadAsync(this.client, url, name, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await this.credentials.RecordUseAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>What the server read from a feed.</summary>
/// <param name="Versions">The versions to import; without states when the feed couldn't say them.</param>
/// <param name="Warnings">What to report, e.g. states that couldn't be read.</param>
internal sealed record FeedFetchResult(IReadOnlyList<ImportedVersion> Versions, IReadOnlyList<string> Warnings);

/// <summary>What the watcher read from a feed.</summary>
/// <param name="Outcome">How it went.</param>
/// <param name="Versions">The versions, when <see cref="FeedReadOutcome.Read"/>; without states when the feed couldn't say them.</param>
/// <param name="Warnings">The feed's warnings.</param>
/// <param name="Error">Why it couldn't be read, or <c>null</c>.</param>
internal sealed record FeedRead(FeedReadOutcome Outcome, IReadOnlyList<ImportedVersion> Versions, IReadOnlyList<string> Warnings, string? Error);
