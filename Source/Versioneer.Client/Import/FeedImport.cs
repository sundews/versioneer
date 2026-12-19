// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedImport.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Import;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.Api;
using Versioneer.Feeds;
using Versioneer.Feeds.Http;

/// <summary>
/// <c>vnr import</c> from feeds (ADR 0016): which feed, which name in it, reading it with a permissive
/// <see cref="FeedClient"/> (vnr runs where the developer's or CI's registries are), with the feed's credential from
/// the environment (ADR 0018), and what is sent to the server.
/// </summary>
internal static class FeedImport
{
    /// <summary>The environment variable holding a token for the imported feed (ADR 0018).</summary>
    public const string TokenVariable = "VERSIONEER_FEED_TOKEN";

    /// <summary>The environment variable holding the user name for the imported feed, with <see cref="PasswordVariable"/>.</summary>
    public const string UsernameVariable = "VERSIONEER_FEED_USERNAME";

    /// <summary>The environment variable holding the password (or token) for the imported feed, with <see cref="UsernameVariable"/>.</summary>
    public const string PasswordVariable = "VERSIONEER_FEED_PASSWORD";

    /// <summary>The user name a token is sent with to NuGet feeds, which take tokens as the password of HTTP Basic.</summary>
    public const string TokenUsername = "vnr";

    /// <summary>Gets the environment variables a feed's credential is read from.</summary>
    public static IReadOnlyList<string> CredentialVariables { get; } = [TokenVariable, UsernameVariable, PasswordVariable];

    /// <summary>Gets the User-Agent sent to feeds, like the one sent to the server.</summary>
    public static string UserAgent { get; } = $"vnr/{typeof(FeedImport).Assembly.GetName().Version?.ToString(3) ?? "0"}";

    /// <summary>
    /// Resolves a feed import: the source must fit the package's ecosystem, the URL must be an absolute http(s) URL
    /// (<c>sparse+</c> is dropped; none is the public registry), and the name defaults to the package's name in the
    /// feed's spelling.
    /// </summary>
    /// <param name="type">The source type, e.g. <c>nuget-v3</c>.</param>
    /// <param name="url">The feed URL, or empty for the source's public registry.</param>
    /// <param name="package">The package, e.g. <c>nuget/Acme.Tool</c>.</param>
    /// <param name="name">The <c>--name</c> option: the package's name in the feed, or <c>null</c>.</param>
    /// <returns>The feed to read.</returns>
    /// <exception cref="FormatException">The type isn't a feed, doesn't fit the package, or the URL or name is invalid.</exception>
    public static FeedTarget Resolve(string type, string? url, string package, string? name)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(package);
        var source = FeedSources.Find(type) ?? throw new FormatException($"'{type}' isn't a feed source. Use one of {string.Join(", ", FeedSources.All.Select(x => x.Type))}.");
        var (ecosystem, packageName) = VersioneerClient.ParsePackage(package);
        if (!FeedSources.Fits(type, ecosystem))
        {
            var fitting = FeedSources.For(ecosystem);
            var instead = fitting.Count == 0
                ? $"No feed source reads {ecosystem} packages yet; use git:<remote> or file:<path>."
                : $"For {ecosystem} packages, use {string.Join(", ", fitting.Select(x => x.Type))}, git:<remote> or file:<path>.";
            throw new FormatException($"{type} can't import into {package}: it reads {string.Join(" and ", source.Ecosystems)} packages. {instead}");
        }

        if (!FeedSources.TryParseUrl(source, url, out var uri, out var error))
        {
            throw new FormatException(error);
        }

        if (name != null && (string.IsNullOrWhiteSpace(name) || FeedSources.IsDotSegment(name)))
        {
            throw new FormatException($"--name '{name}' isn't a package name in a feed.");
        }

        var feedName = name?.Trim() ?? source.FeedName(packageName);
        return new FeedTarget(source, uri, feedName, new ImportSource(source.Type, uri.AbsoluteUri, FeedSources.StoredName(source, packageName, name)), !string.IsNullOrWhiteSpace(url));
    }

    /// <summary>
    /// Reads the imported feed's credential from the environment (ADR 0018): <see cref="TokenVariable"/>, sent as
    /// <c>basic</c> with the user name <see cref="TokenUsername"/> to NuGet feeds, as <c>bearer</c> to npm registries
    /// and as <c>token</c> to Cargo registries; or <see cref="UsernameVariable"/> with <see cref="PasswordVariable"/>,
    /// sent as <c>basic</c>. It covers the feed's origin only (scheme, host and port), so it is never sent elsewhere.
    /// Empty variables count as not set.
    /// </summary>
    /// <param name="target">The feed.</param>
    /// <param name="environment">Reads an environment variable.</param>
    /// <returns>The credential, or <c>null</c> when none is set.</returns>
    /// <exception cref="FormatException">The variables don't fit together, or a value can't be sent; the message never has the secret.</exception>
    public static FeedImportCredential? Credential(FeedTarget target, Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(environment);
        var token = Variable(environment, TokenVariable);
        var username = Variable(environment, UsernameVariable);
        var password = Variable(environment, PasswordVariable);
        var prefix = Prefix(target.Url);

        // The variables aren't tied to a host: never send them to a public registry nobody named.
        if (!target.UrlGiven && (token != null || username != null || password != null))
        {
            throw new FormatException(
                $"A feed credential is set ({string.Join(", ", CredentialVariables.Where(x => Variable(environment, x) != null))}), but no feed URL was given, " +
                $"and vnr doesn't send it to the public registry {target.Url}. Give the private feed's URL, e.g. --from {target.Source.Type}:https://…, or unset the variables.");
        }

        if (username != null || password != null)
        {
            if (token != null)
            {
                throw new FormatException($"Set either {TokenVariable}, or {UsernameVariable} with {PasswordVariable}, for the feed's credential; not both.");
            }

            if (username == null || password == null)
            {
                throw new FormatException($"{UsernameVariable} and {PasswordVariable} go together: set both (or {TokenVariable} alone) for the feed's credential.");
            }

            username = username.Trim();
            if (username.Contains(':', StringComparison.Ordinal) || username.Any(char.IsControl))
            {
                throw new FormatException($"{UsernameVariable} can't have a ':' or a control character in it: HTTP Basic can't send it.");
            }

            EnsureSendable(FeedCredential.Basic, password, PasswordVariable);
            return new FeedImportCredential(new FeedCredential(prefix, FeedCredential.Basic, username, password), $"{UsernameVariable} and {PasswordVariable}");
        }

        if (token == null)
        {
            return null;
        }

        token = token.Trim();
        var credential = target.Source.Type switch
        {
            "nuget-v3" => new FeedCredential(prefix, FeedCredential.Basic, TokenUsername, token),
            "npm" => new FeedCredential(prefix, FeedCredential.Bearer, null, token),
            "cargo-sparse" => new FeedCredential(prefix, FeedCredential.Token, null, token),
            _ => throw new FormatException($"{target.Source.Type} feeds don't take {TokenVariable} yet; use {UsernameVariable} and {PasswordVariable}."),
        };
        EnsureSendable(credential.Scheme, token, TokenVariable);
        return new FeedImportCredential(credential, TokenVariable);
    }

    /// <summary>Gets the prefix a feed's credential covers: the feed URL's origin (scheme, host and port), with a <c>/</c>.</summary>
    /// <param name="url">The feed's URL.</param>
    /// <returns>E.g. <c>https://pkgs.dev.azure.com/</c> for <c>https://pkgs.dev.azure.com/acme/_packaging/feed/nuget/v3/index.json</c>.</returns>
    public static Uri Prefix(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return new Uri(url.GetLeftPart(UriPartial.Authority) + "/", UriKind.Absolute);
    }

    /// <summary>Says which variables to set when a feed answers 401 or 403, or that the credential given was refused.</summary>
    /// <param name="target">The feed.</param>
    /// <param name="credential">The credential that was sent, or <c>null</c>.</param>
    /// <returns>The hint, without the secret.</returns>
    public static string UnauthorizedHint(FeedTarget target, FeedImportCredential? credential)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (credential != null)
        {
            return $"The feed refused the credential from {credential.From} (sent as {credential.Credential.Scheme} to {credential.Credential.Prefix}): check that it may read the feed.";
        }

        var how = target.Source.Type switch
        {
            "nuget-v3" => $"a token or personal access token, sent as basic with the user name {TokenUsername}",
            "npm" => "a token, sent as bearer",
            "cargo-sparse" => "a token, sent as the Authorization header as it is",
            _ => "a token",
        };
        return $"The feed wants credentials: set {TokenVariable} ({how}), or {UsernameVariable} and {PasswordVariable} (sent as basic). They are sent to {Prefix(target.Url)} only.";
    }

    /// <summary>Reads a feed with <c>vnr</c>'s permissive policy.</summary>
    /// <param name="target">The feed.</param>
    /// <param name="handler">The HTTP handler (replaced in tests), or <c>null</c>.</param>
    /// <param name="credential">The feed's credential, or <c>null</c> to send none.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What the feed has.</returns>
    /// <exception cref="FeedException">The feed can't be read.</exception>
    public static async Task<FeedReadResult> ReadAsync(FeedTarget target, HttpMessageHandler? handler, FeedCredential? credential, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        using var client = new FeedClient(FeedFetchPolicy.Permissive(UserAgent), handler, credential == null ? null : FeedCredential.Of([credential]));
        return await target.Source.ReadAsync(client, target.Url, target.Name, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the versions to send: each with its state and its publish time (UTC); when the feed couldn't tell the
    /// states (<see cref="FeedReadResult.StatesKnown"/> is <c>false</c>), without either, so the server keeps what it
    /// knows.
    /// </summary>
    /// <param name="result">What the feed has.</param>
    /// <returns>The versions.</returns>
    public static IReadOnlyList<ImportedVersion> ToImported(FeedReadResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.StatesKnown
            ? [.. result.Versions.Select(x => new ImportedVersion(x.Version, x.StateName, x.PublishedAt?.UtcDateTime))]
            : [.. result.Versions.Select(x => new ImportedVersion(x.Version))];
    }

    /// <summary>Describes a version for a dry run: its state when it isn't listed, and its publish time when known.</summary>
    /// <param name="version">The version.</param>
    /// <returns>E.g. <c>1.2.3 (unlisted) published 2026-11-28T10:00:00Z</c>.</returns>
    public static string Describe(ImportedVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        var state = version.State is null or "listed" ? string.Empty : $" ({version.State})";
        var published = version.PublishedAt is { } time
            ? " published " + DateTime.SpecifyKind(time, time.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : time.Kind).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
            : string.Empty;
        return version.Version + state + published;
    }

    private static string? Variable(Func<string, string?> environment, string name) =>
        environment(name) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;

    // HttpClient's or the header's own errors might show the value: refuse it here, by the variable's name only.
    private static void EnsureSendable(string scheme, string secret, string variable)
    {
        if (!FeedCredential.IsSendable(scheme, secret, out var reason))
        {
            throw new FormatException($"{variable} can't be sent as a {scheme} credential: {reason}.");
        }
    }
}

/// <summary>A feed to import from.</summary>
/// <param name="Source">The source.</param>
/// <param name="Url">The feed's URL.</param>
/// <param name="Name">The package's name in the feed.</param>
/// <param name="ImportSource">The source as sent to the server: the canonical URL, and the name only when it was given.</param>
/// <param name="UrlGiven">Whether the URL was given, rather than the source's public registry.</param>
internal sealed record FeedTarget(IFeedSource Source, Uri Url, string Name, ImportSource ImportSource, bool UrlGiven = true);

/// <summary>A feed's credential read from the environment, and which variables it came from (for messages).</summary>
/// <param name="Credential">The credential; its secret is never printed.</param>
/// <param name="From">The variables it came from, e.g. <c>VERSIONEER_FEED_TOKEN</c>.</param>
internal sealed record FeedImportCredential(FeedCredential Credential, string From)
{
    /// <inheritdoc/>
    public override string ToString() => $"{this.Credential} from {this.From}";
}
