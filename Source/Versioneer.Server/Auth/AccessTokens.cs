// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AccessTokens.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Auth;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Names;
using Versioneer.Domain.Versioning;

/// <summary>
/// Versioneer's own access tokens: short-lived ES256 JWTs (plan §7). They carry everything a request needs, so no
/// database lookup is made to authorize it, and any instance can validate them.
/// </summary>
internal sealed class AccessTokens
{
    private const string AccountClaim = "acct";
    private const string ScopeClaim = "scope";
    private const string RunClaim = "run";
    private const string CommitClaim = "sha";
    private readonly AuthSettings settings;
    private readonly SigningKeys keys;
    private readonly EcosystemRegistry ecosystems;
    private readonly JsonWebTokenHandler handler = new();

    /// <summary>Initializes a new instance of the <see cref="AccessTokens"/> class.</summary>
    /// <param name="settings">The settings.</param>
    /// <param name="keys">The signing keys.</param>
    /// <param name="ecosystems">The ecosystems, to read the patterns in a scope.</param>
    public AccessTokens(AuthSettings settings, SigningKeys keys, EcosystemRegistry ecosystems)
    {
        this.settings = settings;
        this.keys = keys;
        this.ecosystems = ecosystems;
    }

    /// <summary>Creates a token for a caller.</summary>
    /// <param name="caller">The caller.</param>
    /// <returns>The token.</returns>
    public string Create(Caller caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var claims = new Dictionary<string, object>
        {
            [JwtRegisteredClaimNames.Sub] = caller.Subject,
            [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString("N"),
            [ScopeClaim] = caller.Scope(),
        };
        if (caller.AccountId is { } accountId)
        {
            claims[AccountClaim] = accountId.ToString(CultureInfo.InvariantCulture);
        }

        if (caller.RunIdentity != null)
        {
            claims[RunClaim] = caller.RunIdentity;
        }

        if (caller.Commit != null)
        {
            claims[CommitClaim] = caller.Commit;
        }

        return this.handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = this.settings.Issuer,
            Audience = AuthSettings.ApiAudience,
            Expires = DateTime.UtcNow.Add(AuthSettings.AccessTokenLifetime),
            Claims = claims,
            SigningCredentials = new SigningCredentials(this.keys.Current, SecurityAlgorithms.EcdsaSha256),
        });
    }

    /// <summary>Validates a token.</summary>
    /// <param name="token">The token.</param>
    /// <returns>The caller, or <c>null</c> if the token is invalid or expired.</returns>
    public async Task<Caller?> ValidateAsync(string token)
    {
        var result = await this.handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = this.settings.Issuer,
            ValidAudience = AuthSettings.ApiAudience,
            IssuerSigningKeys = this.keys.ValidationKeys,
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
            ClockSkew = TimeSpan.FromSeconds(30),
        }).ConfigureAwait(false);
        if (!result.IsValid)
        {
            return null;
        }

        var subject = result.Claims.TryGetValue(JwtRegisteredClaimNames.Sub, out var sub) ? sub as string : null;
        var scope = result.Claims.TryGetValue(ScopeClaim, out var value) ? value as string ?? string.Empty : string.Empty;
        if (string.IsNullOrEmpty(subject))
        {
            return null;
        }

        long? accountId = result.Claims.TryGetValue(AccountClaim, out var account) && long.TryParse(account as string, CultureInfo.InvariantCulture, out var id) ? id : null;
        var run = result.Claims.TryGetValue(RunClaim, out var runValue) ? runValue as string : null;
        var commit = result.Claims.TryGetValue(CommitClaim, out var commitValue) && CommitSha.TryNormalize(commitValue as string, out var sha) ? sha : null;
        var entries = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (entries.Contains("admin"))
        {
            return new Caller(subject, accountId, true, [], run, commit);
        }

        var grants = new Dictionary<ClaimPattern, Grant>();
        foreach (var entry in entries)
        {
            var colon = entry.LastIndexOf(':');
            if (colon <= 0 || !ClaimPattern.TryParse(entry[..colon], this.ecosystems, out var pattern, out _))
            {
                continue;
            }

            var permission = entry[(colon + 1)..];
            var grant = grants.TryGetValue(pattern, out var existing) ? existing : new Grant(pattern, false, false, false);
            grants[pattern] = permission switch
            {
                "stable" => grant with { Stable = true },
                "prerelease" => grant with { Prerelease = true },
                "bump" => grant with { Bump = true },
                _ => grant,
            };
        }

        return new Caller(subject, accountId, false, [.. grants.Values], run, commit);
    }
}
