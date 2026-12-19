// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedCredentialEndpoints.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Api;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Versioneer.Domain.Management;
using Versioneer.Feeds.Http;
using Versioneer.Infrastructure.Feeds;
using Versioneer.Server.Auth;
using Versioneer.Server.Feeds;

/// <summary>
/// The <c>/v1/feed-credentials</c> endpoints (ADR 0018): the credentials the server sends to internal feeds, one per URL
/// prefix. Admin only, and only on a server with a credential key. Secrets go in, encrypted, and never come out: not in
/// answers, errors, logs or the audit log.
/// </summary>
internal static class FeedCredentialEndpoints
{
    private const int MaxPrefixLength = 2048;
    private const int MaxUsernameLength = 256;
    private const int MaxSecretLength = 8192;

    /// <summary>Maps the endpoints.</summary>
    /// <param name="app">The route builder.</param>
    public static void MapFeedCredentialEndpoints(this IEndpointRouteBuilder app)
    {
        var credentials = app.MapGroup("/v1/feed-credentials").AddEndpointFilter<ProblemFilter>().WithTags("Feeds");
        credentials.MapGet("/", ListAsync)
            .WithSummary("Lists the feed credentials, without their secrets. Admin.")
            .Produces<IReadOnlyList<FeedCredentialResponse>>()
            .ProducesProblem(StatusCodes.Status400BadRequest);
        credentials.MapPut("/", SetAsync)
            .WithSummary("Adds the credential for a URL prefix, or replaces the one it has. The prefix must be one the server may fetch. Admin.")
            .Produces<FeedCredentialResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest);
        credentials.MapDelete("/{id}", DeleteAsync)
            .WithSummary("Removes a feed credential. Admin.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    /// <summary>
    /// Puts a credential's prefix in its canonical form: an absolute http(s) URL without user info, query or fragment,
    /// written one way (lower-case scheme and host, no default port), its path ending in <c>/</c>; and checks that the
    /// server may fetch it (the allow-list). The messages never repeat what was sent, which could hold a secret.
    /// </summary>
    /// <param name="prefix">The prefix as sent.</param>
    /// <param name="fetcher">The fetcher, whose guard decides what may be fetched.</param>
    /// <returns>The canonical prefix.</returns>
    /// <exception cref="ManagementException">The prefix is invalid (<see cref="ManagementError.InvalidRequest"/>).</exception>
    internal static string CanonicalPrefix(string? prefix, FeedFetcher fetcher)
    {
        ArgumentNullException.ThrowIfNull(fetcher);
        var text = prefix?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            throw Invalid("'prefix' is required: the URL the credential is for, e.g. https://pkgs.dev.azure.com/acme/.");
        }

        if (text.Length > MaxPrefixLength
            || !Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || string.IsNullOrEmpty(uri.Host))
        {
            throw Invalid("'prefix' must be an absolute http(s) URL, e.g. https://pkgs.dev.azure.com/acme/.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw Invalid("'prefix' mustn't hold a user name or password; send them as 'username' and 'secret'.");
        }

        if (text.Contains('?', StringComparison.Ordinal) || text.Contains('#', StringComparison.Ordinal))
        {
            throw Invalid("'prefix' can't have a query or a fragment: a credential covers a URL path and everything below it.");
        }

        var canonical = uri.AbsoluteUri.EndsWith('/') ? uri.AbsoluteUri : uri.AbsoluteUri + "/";
        if (!fetcher.MayFetch(new Uri(canonical), out var reason))
        {
            throw Invalid($"The server may not fetch {canonical}, so it needs no credential for it: {reason}.");
        }

        return canonical;
    }

    /// <summary>Checks a credential to store, and puts it in its canonical form.</summary>
    /// <param name="body">The body as sent.</param>
    /// <param name="fetcher">The fetcher, whose guard decides what may be fetched.</param>
    /// <returns>The credential.</returns>
    /// <exception cref="ManagementException">The credential is invalid (<see cref="ManagementError.InvalidRequest"/>).</exception>
    internal static FeedCredential Check(FeedCredentialBody body, FeedFetcher fetcher)
    {
        ArgumentNullException.ThrowIfNull(body);
        var prefix = CanonicalPrefix(body.Prefix, fetcher);
        var scheme = FeedCredential.Schemes.FirstOrDefault(x => string.Equals(x, body.Scheme?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw Invalid($"'scheme' must be one of {string.Join(", ", FeedCredential.Schemes)}.");
        string? username = null;
        if (scheme == FeedCredential.Basic)
        {
            username = body.Username;
            if (string.IsNullOrWhiteSpace(username))
            {
                throw Invalid("A basic credential needs a 'username'.");
            }

            if (username.Length > MaxUsernameLength || username.Contains(':', StringComparison.Ordinal) || username.Any(char.IsControl))
            {
                throw Invalid(string.Create(CultureInfo.InvariantCulture, $"'username' can have at most {MaxUsernameLength} characters, and no ':' or control characters."));
            }
        }
        else if (!string.IsNullOrEmpty(body.Username))
        {
            throw Invalid($"Only a basic credential has a 'username'; a {scheme} one sends the secret alone.");
        }

        var secret = body.Secret;
        if (string.IsNullOrEmpty(secret))
        {
            throw Invalid("'secret' is required: the password or token.");
        }

        if (!FeedCredential.IsSendable(scheme, secret, out var reason))
        {
            throw Invalid($"'secret' can't be sent as a {scheme} credential: {reason}.");
        }

        var credential = new FeedCredential(new Uri(prefix), scheme, username, secret);
        try
        {
            _ = credential.Header();
        }
        catch (FormatException)
        {
            throw Invalid($"'secret' can't be sent in an Authorization header as a {scheme} credential.");
        }

        return credential;
    }

    private static ManagementException Invalid(string message) => new(ManagementError.InvalidRequest, message);

    /// <summary>Requires the admin, then a credential key: without one the server stores no credentials.</summary>
    private static ProblemHttpResult? Require(HttpContext http, FeedCredentialKeys keys, out Caller caller)
    {
        caller = Caller.Of(http);
        if (Problems.RequireAdmin(caller) is { } problem)
        {
            return problem;
        }

        return keys.IsEnabled ? null : throw new ManagementException(ManagementError.FeedCredentialsDisabled, FeedCredentialKeys.DisabledMessage);
    }

    private static async Task<IResult> ListAsync(HttpContext http, FeedCredentialKeys keys, FeedCredentialStore store, CancellationToken cancellationToken)
    {
        if (Require(http, keys, out _) is { } problem)
        {
            return problem;
        }

        var credentials = await store.ListAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(credentials.Select(ToResponse).ToList());
    }

    private static async Task<IResult> SetAsync(
        FeedCredentialBody body,
        HttpContext http,
        FeedCredentialKeys keys,
        FeedCredentialStore store,
        FeedCredentialCache cache,
        FeedFetcher fetcher,
        CancellationToken cancellationToken)
    {
        if (Require(http, keys, out var caller) is { } problem)
        {
            return problem;
        }

        var credential = Check(body, fetcher);
        var prefix = credential.Prefix.AbsoluteUri;
        var (sealedSecret, keyId) = keys.Encrypt(prefix, credential.Secret);
        var stored = await store.SetAsync(new NewFeedCredential(prefix, credential.Scheme, credential.Username, sealedSecret, keyId), caller.Subject, cancellationToken).ConfigureAwait(false);
        cache.Invalidate();
        return TypedResults.Ok(ToResponse(stored));
    }

    private static async Task<IResult> DeleteAsync(string id, HttpContext http, FeedCredentialKeys keys, FeedCredentialStore store, FeedCredentialCache cache, CancellationToken cancellationToken)
    {
        if (Require(http, keys, out var caller) is { } problem)
        {
            return problem;
        }

        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            throw new ManagementException(ManagementError.FeedCredentialNotFound, "There is no such feed credential: an ID is a number, as GET /v1/feed-credentials lists them.");
        }

        await store.DeleteAsync(number, caller.Subject, cancellationToken).ConfigureAwait(false);
        cache.Invalidate();
        return TypedResults.NoContent();
    }

    private static FeedCredentialResponse ToResponse(StoredFeedCredential credential) =>
        new(credential.Id, credential.Prefix, credential.Scheme, credential.Username, credential.CreatedAt, credential.UpdatedAt, credential.LastUsedAt);
}
