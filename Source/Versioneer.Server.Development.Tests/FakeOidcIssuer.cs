// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FakeOidcIssuer.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

/// <summary>
/// An OIDC issuer for tests, like GitHub Actions' (plan §7.1): a discovery document, a JWKS with RSA keys that can be
/// rotated, tokens with GitHub's claims, and GitHub's token request endpoint (<c>ACTIONS_ID_TOKEN_REQUEST_URL</c>).
/// </summary>
public sealed class FakeOidcIssuer : IAsyncDisposable
{
    /// <summary>The bearer token the request endpoint expects, like <c>ACTIONS_ID_TOKEN_REQUEST_TOKEN</c>.</summary>
    public const string RequestToken = "request-token";

    private readonly WebApplication app;
    private readonly List<RsaSecurityKey> keys = [NewKey()];
    private int jwksRequests;

    private FakeOidcIssuer(WebApplication app, string url)
    {
        this.app = app;
        this.Url = url;
    }

    /// <summary>Gets the issuer URL, the tokens' <c>iss</c>.</summary>
    public string Url { get; private set; }

    /// <summary>Gets how often the JWKS was read.</summary>
    public int JwksRequests => this.jwksRequests;

    /// <summary>Gets or sets the claims the request endpoint puts in its tokens.</summary>
    public IDictionary<string, object>? RequestClaims { get; set; }

    /// <summary>Starts an issuer on a free local port.</summary>
    /// <returns>The issuer.</returns>
    public static async Task<FakeOidcIssuer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder(["--urls=http://127.0.0.1:0"]);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        var app = builder.Build();
        var issuer = new FakeOidcIssuer(app, string.Empty);
        app.MapGet("/.well-known/openid-configuration", () => Results.Text($$"""{"issuer":"{{issuer.Url}}","jwks_uri":"{{issuer.Url}}/jwks"}""", "application/json"));
        app.MapGet("/jwks", () =>
        {
            Interlocked.Increment(ref issuer.jwksRequests);
            return Results.Text(issuer.Jwks(), "application/json");
        });
        app.MapGet("/token", (HttpContext http, string? audience) =>
            http.Request.Headers.Authorization.ToString() != "Bearer " + RequestToken || issuer.RequestClaims == null
                ? Results.Unauthorized()
                : Results.Text($$"""{"count":1,"value":"{{issuer.Token(issuer.RequestClaims, audience ?? "missing")}}"}""", "application/json"));
        await app.StartAsync();
        issuer.Url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/');
        return issuer;
    }

    /// <summary>Gets GitHub Actions' claims for a job.</summary>
    /// <param name="repository">The repository.</param>
    /// <param name="gitRef">The ref.</param>
    /// <param name="runId">The run ID.</param>
    /// <param name="repositoryId">The repository ID.</param>
    /// <param name="ownerId">The owner ID.</param>
    /// <param name="workflow">The workflow file.</param>
    /// <param name="environment">The environment, or <c>null</c>.</param>
    /// <returns>The claims.</returns>
    public static Dictionary<string, object> GitHubClaims(
        string repository = "acme/Acme.Tool",
        string gitRef = "refs/heads/main",
        string runId = "1001",
        string repositoryId = "501",
        string ownerId = "77",
        string workflow = ".github/workflows/ci.yml",
        string? environment = null)
    {
        var owner = repository[..repository.IndexOf('/', StringComparison.Ordinal)];
        var claims = new Dictionary<string, object>
        {
            ["sub"] = $"repo:{repository}:ref:{gitRef}",
            ["repository"] = repository,
            ["repository_id"] = repositoryId,
            ["repository_owner"] = owner,
            ["repository_owner_id"] = ownerId,
            ["ref"] = gitRef,
            ["workflow_ref"] = $"{repository}/{workflow}@{gitRef}",
            ["run_id"] = runId,
            ["run_attempt"] = "1",
        };
        if (environment != null)
        {
            claims["environment"] = environment;
        }

        return claims;
    }

    /// <summary>Gets the server arguments that trust this issuer.</summary>
    /// <param name="name">The issuer's name.</param>
    /// <param name="kind">The kind.</param>
    /// <param name="index">The issuer's index in the configuration.</param>
    /// <param name="path">A path after the issuer's URL, for another issuer served by the same keys.</param>
    /// <param name="extra">More settings, e.g. <c>ClaimMap:repository=repo</c>.</param>
    /// <returns>The arguments.</returns>
    public string[] ServerArguments(string name = "github", string kind = "github", int index = 0, string path = "", params string[] extra) =>
    [
        $"--Versioneer:Oidc:Issuers:{index}:Name={name}",
        $"--Versioneer:Oidc:Issuers:{index}:Issuer={this.Url}{path}",
        $"--Versioneer:Oidc:Issuers:{index}:Kind={kind}",
        .. extra.Select(x => $"--Versioneer:Oidc:Issuers:{index}:{x}"),
    ];

    /// <summary>Adds a new key that signs from now on; the JWKS publishes both.</summary>
    public void RotateKey() => this.keys.Add(NewKey());

    /// <summary>Creates a token with GitHub Actions' claims.</summary>
    /// <param name="audience">The audience: the Versioneer server's URL.</param>
    /// <param name="repository">The repository.</param>
    /// <param name="gitRef">The ref.</param>
    /// <param name="runId">The run ID.</param>
    /// <param name="repositoryId">The repository ID.</param>
    /// <param name="ownerId">The owner ID.</param>
    /// <param name="workflow">The workflow file.</param>
    /// <param name="environment">The environment, or <c>null</c>.</param>
    /// <returns>The token.</returns>
    public string GitHubToken(
        string audience,
        string repository = "acme/Acme.Tool",
        string gitRef = "refs/heads/main",
        string runId = "1001",
        string repositoryId = "501",
        string ownerId = "77",
        string workflow = ".github/workflows/ci.yml",
        string? environment = null) =>
        this.Token(GitHubClaims(repository, gitRef, runId, repositoryId, ownerId, workflow, environment), audience);

    /// <summary>Creates a token with any claims, signed with the newest key.</summary>
    /// <param name="claims">The claims.</param>
    /// <param name="audience">The audience.</param>
    /// <param name="lifetime">How long it lives; the default is five minutes.</param>
    /// <param name="issuer">The issuer, if not this one's URL.</param>
    /// <returns>The token.</returns>
    public string Token(IDictionary<string, object> claims, string audience, TimeSpan? lifetime = null, string? issuer = null)
    {
        var expires = DateTime.UtcNow + (lifetime ?? TimeSpan.FromMinutes(5));
        var issuedAt = lifetime < TimeSpan.Zero ? expires - TimeSpan.FromMinutes(5) : DateTime.UtcNow;
        var all = new Dictionary<string, object>(claims) { [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString("N") };
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer ?? this.Url,
            Audience = audience,
            IssuedAt = issuedAt,
            NotBefore = issuedAt,
            Expires = expires,
            Claims = all,
            SigningCredentials = new SigningCredentials(this.keys[^1], SecurityAlgorithms.RsaSha256),
        });
    }

    /// <summary>Gets the JWKS document.</summary>
    /// <returns>The JSON.</returns>
    public string Jwks() =>
        "{\"keys\":[" + string.Join(',', this.keys.Select(x =>
        {
            var parameters = x.Rsa.ExportParameters(false);
            return $$"""{"kty":"RSA","use":"sig","alg":"RS256","kid":"{{x.KeyId}}","n":"{{Base64UrlEncoder.Encode(parameters.Modulus!)}}","e":"{{Base64UrlEncoder.Encode(parameters.Exponent!)}}"}""";
        })) + "]}";

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await this.app.StopAsync();
        await this.app.DisposeAsync();
    }

    private static RsaSecurityKey NewKey() => new(RSA.Create(2048)) { KeyId = Guid.NewGuid().ToString("N")[..12] };
}
