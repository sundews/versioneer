// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedCredentialCommands.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.Api;
using Versioneer.Feeds.Http;

/// <summary>
/// <c>vnr feed-credentials list|set|remove</c> (ADR 0018): the credentials a self-hosted server reads its internal
/// feeds with. The secret comes from <see cref="SecretVariable"/> or a file, never from the command line, and is never
/// printed. Needs an admin token.
/// </summary>
internal static class FeedCredentialCommands
{
    /// <summary>The environment variable holding the secret for <c>vnr feed-credentials set</c>.</summary>
    public const string SecretVariable = "VERSIONEER_FEED_SECRET";

    /// <summary>The problem code of a server that has no key to store credentials with.</summary>
    public const string Disabled = "FeedCredentialsDisabled";

    /// <summary>The problem code of a credential the server doesn't have.</summary>
    public const string NotFound = "FeedCredentialNotFound";

    /// <summary>Lists the server's feed credentials, without their secrets.</summary>
    /// <param name="context">The context.</param>
    /// <param name="server">The server options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    /// <exception cref="FormatException">The server doesn't store feed credentials.</exception>
    public static async Task<int> ListAsync(CommandContext context, ServerOptions server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var session = Session.Create(context, server);
        var client = session.RequireClient;
        var credentials = await WhenEnabledAsync(client, () => client.ListFeedCredentialsAsync(cancellationToken)).ConfigureAwait(false);
        if (credentials.Count == 0)
        {
            session.Log("The server has no feed credentials. Add one with vnr feed-credentials set.");
            return 0;
        }

        foreach (var credential in credentials.OrderBy(x => x.Prefix, StringComparer.Ordinal))
        {
            context.Out.WriteLine(Describe(credential));
        }

        return 0;
    }

    /// <summary>
    /// Adds or replaces the credential for a prefix. The secret is read from <see cref="SecretVariable"/>, else from
    /// the <c>--secret-file</c>'s contents, trimmed.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    /// <exception cref="FormatException">An option is invalid, there is no secret, or the server doesn't store feed credentials.</exception>
    /// <exception cref="IOException">The secret file can't be read.</exception>
    public static async Task<int> SetAsync(CommandContext context, FeedCredentialOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        var prefix = Prefix(options.Prefix);
        var scheme = Scheme(options.Scheme);
        var username = Username(scheme, options.Username);
        using var session = Session.Create(context, options.Server);
        var client = session.RequireClient;
        var secret = Secret(context, options.SecretFile, scheme);
        var stored = await WhenEnabledAsync(client, () => client.SetFeedCredentialAsync(new FeedCredentialBody(prefix, scheme, username, secret), cancellationToken)).ConfigureAwait(false);
        session.Log($"Set the {stored.Scheme} credential for {stored.Prefix}.");
        context.Out.WriteLine(Describe(stored));
        return 0;
    }

    /// <summary>Removes a feed credential.</summary>
    /// <param name="context">The context.</param>
    /// <param name="server">The server options.</param>
    /// <param name="id">The credential's ID, as <c>vnr feed-credentials list</c> shows it.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    /// <exception cref="FormatException">The ID is invalid or unknown, or the server doesn't store feed credentials.</exception>
    public static async Task<int> RemoveAsync(CommandContext context, ServerOptions server, string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(id);
        if (!long.TryParse(id.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
        {
            throw new FormatException($"'{id}' isn't a feed credential's ID; vnr feed-credentials list shows them.");
        }

        using var session = Session.Create(context, server);
        var client = session.RequireClient;
        try
        {
            await WhenEnabledAsync(client, async () =>
            {
                await client.RemoveFeedCredentialAsync(number, cancellationToken).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
        }
        catch (VersioneerApiException exception) when (exception.Code == NotFound)
        {
            throw new FormatException($"The server has no feed credential {number.ToString(CultureInfo.InvariantCulture)}; vnr feed-credentials list shows them.", exception);
        }

        session.Log($"Removed the feed credential {number.ToString(CultureInfo.InvariantCulture)}.");
        return 0;
    }

    /// <summary>Describes a credential on one line: ID, prefix, scheme, user name and when it was last used.</summary>
    /// <param name="credential">The credential.</param>
    /// <returns>E.g. <c>3  https://pkgs.dev.azure.com/acme/  basic  ci  last used 2026-12-01T10:00:00Z</c>.</returns>
    public static string Describe(FeedCredentialResponse credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        var lastUsed = credential.LastUsedAt is { } time ? "last used " + Utc(time) : "never used";
        return string.Create(CultureInfo.InvariantCulture, $"{credential.Id}  {credential.Prefix}  {credential.Scheme}  {credential.Username ?? "-"}  {lastUsed}");
    }

    /// <summary>
    /// Checks a prefix: an absolute http(s) URL without user info, query or fragment. Its path gets a trailing
    /// <c>/</c>, which covers the same URLs (ADR 0018). The server checks it against its allow-list.
    /// </summary>
    /// <param name="prefix">The <c>--prefix</c> option.</param>
    /// <returns>The canonical prefix.</returns>
    /// <exception cref="FormatException">It isn't such a URL; the message doesn't repeat a URL that may carry a secret.</exception>
    public static string Prefix(string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        if (!Uri.TryCreate(prefix.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || string.IsNullOrEmpty(uri.Host))
        {
            throw new FormatException("--prefix needs an absolute http(s) URL, e.g. https://pkgs.dev.azure.com/acme/.");
        }

        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw new FormatException("--prefix can't have user info, a query or a fragment in it: the prefix is stored, listed and audited. Give the secret with " + SecretVariable + " or --secret-file.");
        }

        var canonical = uri.AbsoluteUri;
        return canonical.EndsWith('/') ? canonical : canonical + "/";
    }

    /// <summary>Checks a scheme.</summary>
    /// <param name="scheme">The <c>--scheme</c> option.</param>
    /// <returns><c>basic</c>, <c>bearer</c> or <c>token</c>.</returns>
    /// <exception cref="FormatException">It's none of them.</exception>
    public static string Scheme(string scheme)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        var trimmed = scheme.Trim();
        return FeedCredential.Schemes.FirstOrDefault(x => string.Equals(x, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? throw new FormatException($"--scheme '{scheme}' isn't one of {string.Join(", ", FeedCredential.Schemes)}: basic for NuGet feeds (user name and password or token), bearer for npm registries, token for Cargo registries.");
    }

    /// <summary>Checks the user name: required for <c>basic</c>, and only taken there.</summary>
    /// <param name="scheme">The scheme.</param>
    /// <param name="username">The <c>--username</c> option.</param>
    /// <returns>The user name, or <c>null</c>.</returns>
    /// <exception cref="FormatException">It's missing for <c>basic</c>, given for another scheme, or can't be sent.</exception>
    public static string? Username(string scheme, string? username)
    {
        var trimmed = string.IsNullOrWhiteSpace(username) ? null : username.Trim();
        if (scheme != FeedCredential.Basic)
        {
            return trimmed == null ? null : throw new FormatException($"--username is for the basic scheme only; {scheme} sends the secret alone.");
        }

        if (trimmed == null)
        {
            throw new FormatException("The basic scheme needs --username (for a token, any name the registry accepts, e.g. the account's).");
        }

        return trimmed.Contains(':', StringComparison.Ordinal) || trimmed.Any(char.IsControl)
            ? throw new FormatException("--username can't have a ':' or a control character in it: HTTP Basic can't send it.")
            : trimmed;
    }

    /// <summary>Reads the secret: <see cref="SecretVariable"/>, else the file's contents, trimmed.</summary>
    /// <param name="context">The context.</param>
    /// <param name="secretFile">The <c>--secret-file</c> option, or <c>null</c>.</param>
    /// <param name="scheme">The scheme.</param>
    /// <returns>The secret.</returns>
    /// <exception cref="FormatException">There is none, or it can't be sent; the message never has the secret.</exception>
    /// <exception cref="IOException">The file can't be read.</exception>
    public static string Secret(CommandContext context, string? secretFile, string scheme)
    {
        ArgumentNullException.ThrowIfNull(context);
        string secret;
        string from;
        if (context.Environment(SecretVariable) is { } variable && !string.IsNullOrWhiteSpace(variable))
        {
            if (secretFile != null)
            {
                context.Error.WriteLine($"vnr: {SecretVariable} is set; --secret-file is ignored.");
            }

            secret = variable.Trim();
            from = SecretVariable;
        }
        else if (secretFile != null)
        {
            var path = context.FullPath(secretFile);
            if (!File.Exists(path))
            {
                throw new FormatException($"The secret file '{secretFile}' doesn't exist.");
            }

            secret = File.ReadAllText(path).Trim();
            from = $"The secret file '{secretFile}'";
            if (secret.Length == 0)
            {
                throw new FormatException($"{from} is empty.");
            }
        }
        else
        {
            throw new FormatException($"No secret: set {SecretVariable} or give --secret-file <path> (never on the command line, where shells and process lists keep it).");
        }

        // The server's rule, so a secret it would refuse is explained here, by its source, not by the server.
        if (!FeedCredential.IsSendable(scheme, secret, out var reason))
        {
            throw new FormatException($"The secret can't be sent as a {scheme} credential ({from}): {reason}.");
        }

        return secret;
    }

    private static string Utc(DateTime time) =>
        DateTime.SpecifyKind(time, time.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : time.Kind).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Calls the server, explaining <see cref="Disabled"/>: the server has no key to store credentials with.</summary>
    private static async Task<T> WhenEnabledAsync<T>(VersioneerClient client, Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (VersioneerApiException exception) when (exception.Code == Disabled)
        {
            throw new FormatException(
                $"{client.Server} doesn't store feed credentials: it has no Versioneer:Feeds:CredentialKey (the public instance never stores any). "
                + $"On a self-hosted instance, set it to 32 random bytes, base64, or a file holding them, and restart the server. The server said: {exception.Message}",
                exception);
        }
    }
}

/// <summary>The options of <c>vnr feed-credentials set</c>; the secret isn't one of them.</summary>
/// <param name="Server">The server options.</param>
/// <param name="Prefix">The URL prefix the credential covers.</param>
/// <param name="Scheme"><c>basic</c>, <c>bearer</c> or <c>token</c>.</param>
/// <param name="Username">The user name, for <c>basic</c>.</param>
/// <param name="SecretFile">A file holding the secret, used when <see cref="FeedCredentialCommands.SecretVariable"/> isn't set.</param>
internal sealed record FeedCredentialOptions(ServerOptions Server, string Prefix, string Scheme, string? Username = null, string? SecretFile = null);
