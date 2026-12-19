// --------------------------------------------------------------------------------------------------------------------
// <copyright file="OidcSettings.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Auth.Oidc;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

/// <summary>OIDC trusted publishing settings (<c>Versioneer:Oidc</c>).</summary>
/// <param name="Audience">The default audience, or <c>null</c> for the public URL (or the request's URL without one).</param>
/// <param name="Issuers">The trusted issuers.</param>
internal sealed partial record OidcSettings(string? Audience, IReadOnlyList<OidcIssuer> Issuers)
{
    /// <summary>The identity fields a <c>ClaimMap</c> may set.</summary>
    public static readonly IReadOnlyList<string> Fields = ["repository", "repositoryId", "owner", "ownerId", "ref", "workflow", "environment", "runId", "commit"];

    /// <summary>Reads the settings.</summary>
    /// <param name="configuration">The configuration.</param>
    /// <returns>The settings.</returns>
    /// <exception cref="InvalidOperationException">An issuer is misconfigured.</exception>
    public static OidcSettings From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection("Versioneer:Oidc");
        var issuers = new List<OidcIssuer>();
        foreach (var child in section.GetSection("Issuers").GetChildren())
        {
            var key = $"Versioneer:Oidc:Issuers:{child.Key}";
            var name = child["Name"]?.Trim();

            // An issuer whose settings are all empty is turned off, e.g. by clearing the fields of a container template.
            if (string.IsNullOrWhiteSpace(child.Value) && child.AsEnumerable(makePathsRelative: true).All(x => string.IsNullOrWhiteSpace(x.Value)))
            {
                continue;
            }

            if (string.IsNullOrEmpty(name) || !IssuerName().IsMatch(name))
            {
                throw new InvalidOperationException($"{key}:Name must be lower-case letters, digits and hyphens, e.g. github.");
            }

            if (issuers.Any(x => x.Name == name))
            {
                throw new InvalidOperationException($"{key}:Name: the issuer name '{name}' is used twice.");
            }

            var issuer = child["Issuer"]?.Trim();
            if (!IsAllowedUrl(issuer))
            {
                throw new InvalidOperationException($"{key}:Issuer must be an https URL (http only on a loopback address), e.g. https://token.actions.githubusercontent.com.");
            }

            if (issuers.Any(x => x.Issuer == issuer!.TrimEnd('/')))
            {
                throw new InvalidOperationException($"{key}:Issuer: {issuer} is configured twice; tokens must identify one issuer.");
            }

            if (!Enum.TryParse<OidcKind>(child["Kind"], ignoreCase: true, out var kind) || int.TryParse(child["Kind"], out _))
            {
                throw new InvalidOperationException($"{key}:Kind must be github, gitlab, entra or generic.");
            }

            var jwksUri = Empty(child["JwksUri"]);
            if (jwksUri != null && !IsAllowedUrl(jwksUri))
            {
                throw new InvalidOperationException($"{key}:JwksUri must be an https URL (http only on a loopback address).");
            }

            var claimMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in child.GetSection("ClaimMap").GetChildren())
            {
                var field = Fields.FirstOrDefault(x => string.Equals(x, entry.Key, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"{key}:ClaimMap:{entry.Key} isn't a field. Use {string.Join(", ", Fields)}.");
                if (Empty(entry.Value) is { } claim)
                {
                    claimMap[field] = claim;
                }
            }

            if (kind == OidcKind.Generic && !claimMap.ContainsKey("repository"))
            {
                throw new InvalidOperationException($"{key}: a generic issuer needs ClaimMap:repository, the claim trust policies match as the repository.");
            }

            issuers.Add(new OidcIssuer(name, issuer!.TrimEnd('/'), kind, Empty(child["Audience"]), jwksUri, Empty(child["JwksFile"]), claimMap));
        }

        return new OidcSettings(Empty(section["Audience"]), issuers);
    }

    /// <summary>Gets a value indicating whether the server may fetch a URL: https, or http on a loopback address (tests, local issuers).</summary>
    /// <param name="value">The URL.</param>
    /// <returns><c>true</c> if allowed.</returns>
    public static bool IsAllowedUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && (uri.IsLoopback || (IPAddress.TryParse(uri.Host, out var address) && IPAddress.IsLoopback(address)))));

    /// <summary>Finds the issuer of a token by its <c>iss</c>, ignoring a trailing slash.</summary>
    /// <param name="issuer">The token's issuer.</param>
    /// <returns>The issuer, or <c>null</c>.</returns>
    public OidcIssuer? Find(string? issuer) =>
        issuer == null ? null : this.Issuers.FirstOrDefault(x => string.Equals(x.Issuer, issuer.TrimEnd('/'), StringComparison.Ordinal));

    /// <summary>Finds an issuer by name.</summary>
    /// <param name="name">The name.</param>
    /// <returns>The issuer, or <c>null</c>.</returns>
    public OidcIssuer? Named(string? name) => this.Issuers.FirstOrDefault(x => x.Name == name);

    private static string? Empty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex IssuerName();
}

/// <summary>An OIDC issuer the server trusts (<c>Versioneer:Oidc:Issuers:n</c>).</summary>
/// <param name="Name">The name trust policies refer to, e.g. <c>github</c>.</param>
/// <param name="Issuer">The tokens' <c>iss</c>, e.g. <c>https://token.actions.githubusercontent.com</c>.</param>
/// <param name="Kind">The claim mapping.</param>
/// <param name="Audience">The <c>aud</c> tokens must have, or <c>null</c> for the server's audience.</param>
/// <param name="JwksUri">Where the signing keys are, or <c>null</c> to read <c>jwks_uri</c> from the issuer's discovery document.</param>
/// <param name="JwksFile">A file holding the signing keys, for an issuer the server can't reach, or <c>null</c>.</param>
/// <param name="ClaimMap">Claim names that override the kind's mapping: field → claim.</param>
internal sealed record OidcIssuer(string Name, string Issuer, OidcKind Kind, string? Audience, string? JwksUri, string? JwksFile, IReadOnlyDictionary<string, string> ClaimMap);
