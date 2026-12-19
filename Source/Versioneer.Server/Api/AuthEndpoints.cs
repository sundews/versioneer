// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AuthEndpoints.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Api;

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Versioneer.Server.Auth;
using Versioneer.Server.Auth.Oidc;

/// <summary><c>POST /v1/auth/token</c>, the JWKS and the trusted OIDC issuers (plan §7).</summary>
internal static class AuthEndpoints
{
    /// <summary>The token endpoint's path.</summary>
    public const string TokenPath = "/v1/auth/token";

    private const string ClientCredentials = "client_credentials";
    private const string JwtBearerAssertion = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
    private const string TokenExchange = "urn:ietf:params:oauth:grant-type:token-exchange";
    private const string JwtTokenType = "urn:ietf:params:oauth:token-type:jwt";
    private const string IdTokenType = "urn:ietf:params:oauth:token-type:id_token";
    private const string AccessTokenType = "urn:ietf:params:oauth:token-type:access_token";

    /// <summary>Maps the endpoints.</summary>
    /// <param name="app">The route builder.</param>
    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(TokenPath, TokenAsync)
            .WithTags("Auth")
            .WithSummary("Exchanges a CI job's OIDC token (RFC 8693) or a client assertion signed with a deploy key (RFC 7523) for a 15-minute access token.")
            .Produces<TokenResponse>()
            .Produces<TokenError>(StatusCodes.Status400BadRequest)
            .Produces<TokenError>(StatusCodes.Status401Unauthorized)
            .Produces<TokenError>(StatusCodes.Status503ServiceUnavailable);
        app.MapGet("/.well-known/jwks.json", (SigningKeys keys) => Results.Text(keys.Jwks, "application/json"))
            .WithTags("Auth")
            .WithSummary("The public keys that sign access tokens: the current and the next one.");
        app.MapGet("/v1/oidc/issuers", ListIssuers)
            .WithTags("Auth")
            .WithSummary("The OIDC issuers whose tokens the server exchanges, and the audience to request tokens for (plan §7.1).")
            .Produces<IReadOnlyList<OidcIssuerResponse>>();
    }

    /// <summary>Gets the server's own audience: the public URL, or the request's base URL without one.</summary>
    /// <param name="http">The request.</param>
    /// <param name="settings">The settings.</param>
    /// <returns>The audience, without a trailing slash.</returns>
    public static string ServerAudience(HttpContext http, AuthSettings settings) =>
        settings.PublicUrl != null ? settings.Issuer : $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}".TrimEnd('/');

    private static Microsoft.AspNetCore.Http.HttpResults.Ok<List<OidcIssuerResponse>> ListIssuers(HttpContext http, OidcSettings oidc, AuthSettings settings)
    {
        var audience = oidc.Audience ?? ServerAudience(http, settings);
        return TypedResults.Ok(oidc.Issuers.Select(x => new OidcIssuerResponse(x.Name, x.Issuer, x.Kind.ToString().ToLowerInvariant(), x.Audience ?? audience)).ToList());
    }

    private static async Task<IResult> TokenAsync(HttpContext http, ClientAssertions assertions, TrustedPublishing trustedPublishing, OidcSettings oidc, AccessTokens tokens, AuthSettings settings, CancellationToken cancellationToken)
    {
        if (!http.Request.HasFormContentType)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_request", "Send the request as application/x-www-form-urlencoded.");
        }

        var form = await http.Request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
        var grantType = form["grant_type"].ToString();
        Caller? caller;
        string? error;
        string? issuedTokenType = null;
        if (grantType == TokenExchange)
        {
            if (oidc.Issuers.Count == 0)
            {
                return Error(StatusCodes.Status400BadRequest, "unsupported_grant_type", "This server trusts no OIDC issuers (Versioneer:Oidc:Issuers). Use a deploy key.");
            }

            var subjectToken = form["subject_token"].ToString();
            if (string.IsNullOrEmpty(subjectToken) || form["subject_token_type"].ToString() is not (JwtTokenType or IdTokenType))
            {
                return Error(StatusCodes.Status400BadRequest, "invalid_request", $"Send the CI job's OIDC token as subject_token, with subject_token_type={JwtTokenType}.");
            }

            if (form["requested_token_type"].ToString() is { Length: > 0 } requested && requested != AccessTokenType)
            {
                return Error(StatusCodes.Status400BadRequest, "invalid_request", $"Only {AccessTokenType} can be requested.");
            }

            try
            {
                (caller, error) = await trustedPublishing.ExchangeAsync(subjectToken, ServerAudience(http, settings), cancellationToken).ConfigureAwait(false);
            }
            catch (OidcUnavailableException exception)
            {
                http.Response.Headers.RetryAfter = "10";
                return Error(StatusCodes.Status503ServiceUnavailable, "temporarily_unavailable", exception.Message);
            }

            if (caller == null)
            {
                return Error(StatusCodes.Status400BadRequest, "invalid_grant", error!);
            }

            issuedTokenType = AccessTokenType;
        }
        else if (grantType == ClientCredentials && form["client_assertion_type"].ToString() == JwtBearerAssertion && !string.IsNullOrEmpty(form["client_assertion"].ToString()))
        {
            var audiences = new List<string>();
            if (settings.PublicUrl != null)
            {
                audiences.Add(settings.Issuer + TokenPath);
                audiences.Add(settings.Issuer);
            }
            else
            {
                audiences.Add($"{http.Request.Scheme}://{http.Request.Host}{TokenPath}");
            }

            (caller, error) = await assertions.ValidateAsync(form["client_assertion"].ToString(), audiences, http.Connection.RemoteIpAddress, cancellationToken).ConfigureAwait(false);
            if (caller == null)
            {
                return Error(StatusCodes.Status401Unauthorized, "invalid_client", error!);
            }
        }
        else
        {
            return Error(
                StatusCodes.Status400BadRequest,
                "invalid_request",
                $"Send grant_type={TokenExchange} with a CI job's OIDC token, or grant_type={ClientCredentials} with client_assertion_type={JwtBearerAssertion} and a client_assertion signed with a deploy key.");
        }

        http.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(new TokenResponse(tokens.Create(caller), "Bearer", (int)AuthSettings.AccessTokenLifetime.TotalSeconds, caller.Scope(), issuedTokenType));
    }

    private static Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<TokenError> Error(int status, string error, string description) =>
        TypedResults.Json(new TokenError(error, description), ServerJsonContext.Default.TokenError, statusCode: status);
}
