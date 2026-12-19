// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ClientAssertions.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Auth;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Names;
using Versioneer.Infrastructure.Accounts;

/// <summary>
/// Validates client assertions signed with a deploy key or the bootstrap admin key (RFC 7523, plan §7.2): an ES256
/// JWT with <c>kid</c> = <c>iss</c> = <c>sub</c> = the key ID, <c>aud</c> = the token endpoint, a lifetime of at most
/// five minutes and a <c>jti</c> that is accepted once. CI may add <c>run_id</c> (and <c>ref</c>).
/// </summary>
internal sealed class ClientAssertions
{
    private readonly AuthSettings settings;
    private readonly AccountStore accounts;
    private readonly EcosystemRegistry ecosystems;
    private readonly ECDsaSecurityKey? adminKey;
    private readonly JsonWebTokenHandler handler = new();

    /// <summary>Initializes a new instance of the <see cref="ClientAssertions"/> class.</summary>
    /// <param name="settings">The settings.</param>
    /// <param name="accounts">The account store.</param>
    /// <param name="ecosystems">The ecosystems.</param>
    public ClientAssertions(AuthSettings settings, AccountStore accounts, EcosystemRegistry ecosystems)
    {
        this.settings = settings;
        this.accounts = accounts;
        this.ecosystems = ecosystems;
        if (settings.AdminPublicKey != null)
        {
            if (!EcKeys.TryParsePublicKey(EcKeys.ReadPem(settings.AdminPublicKey), out var spki, out var error))
            {
                throw new InvalidOperationException("Versioneer:Admin:PublicKey: " + error);
            }

            this.adminKey = EcKeys.PublicSecurityKey(Convert.ToBase64String(spki), AuthSettings.AdminKeyId);
        }
    }

    /// <summary>Validates an assertion and returns the caller it authenticates.</summary>
    /// <param name="assertion">The JWT.</param>
    /// <param name="audiences">The accepted audiences: the token endpoint URL.</param>
    /// <param name="remoteAddress">The caller's address, for deploy keys limited to networks.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The caller, or the reason it was rejected.</returns>
    public async Task<(Caller? Caller, string? Error)> ValidateAsync(string assertion, IReadOnlyList<string> audiences, IPAddress? remoteAddress, CancellationToken cancellationToken)
    {
        JsonWebToken token;
        try
        {
            token = this.handler.ReadJsonWebToken(assertion);
        }
        catch (ArgumentException)
        {
            return (null, "The client assertion isn't a JWT.");
        }

        var keyId = token.Kid;
        if (string.IsNullOrEmpty(keyId))
        {
            return (null, "The client assertion has no 'kid'.");
        }

        DeployKeyRecord? deployKey = null;
        ECDsaSecurityKey signingKey;
        if (keyId == AuthSettings.AdminKeyId)
        {
            if (this.adminKey == null)
            {
                return (null, "No admin key is configured.");
            }

            signingKey = this.adminKey;
        }
        else
        {
            deployKey = await this.accounts.FindDeployKeyAsync(keyId, cancellationToken).ConfigureAwait(false);
            if (deployKey == null || deployKey.RevokedAt != null || deployKey.ExpiresAt <= DateTime.UtcNow)
            {
                return (null, "The deploy key doesn't exist, was revoked or has expired.");
            }

            signingKey = EcKeys.PublicSecurityKey(deployKey.PublicKey, deployKey.Id);
        }

        var result = await this.handler.ValidateTokenAsync(assertion, new TokenValidationParameters
        {
            ValidIssuer = keyId,
            ValidAudiences = audiences,
            IssuerSigningKey = signingKey,
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.FromSeconds(30),
        }).ConfigureAwait(false);
        if (!result.IsValid)
        {
            return (null, "The client assertion is invalid: " + (result.Exception?.Message ?? "signature, issuer, audience or lifetime"));
        }

        var validated = (JsonWebToken)result.SecurityToken;
        if (validated.Subject != keyId)
        {
            return (null, "The client assertion's 'sub' must be the key ID.");
        }

        if (validated.IssuedAt == DateTime.MinValue || validated.ValidTo - validated.IssuedAt > AuthSettings.MaxAssertionLifetime)
        {
            return (null, $"The client assertion needs 'iat' and may live at most {AuthSettings.MaxAssertionLifetime.TotalMinutes} minutes.");
        }

        if (string.IsNullOrEmpty(validated.Id))
        {
            return (null, "The client assertion has no 'jti'.");
        }

        if (deployKey?.AllowedNetworks is { Count: > 0 } networks && !IsAllowed(remoteAddress, networks))
        {
            return (null, "The deploy key isn't allowed from this address.");
        }

        if (!await this.accounts.UseAssertionAsync(keyId, validated.Id, validated.ValidTo, cancellationToken).ConfigureAwait(false))
        {
            return (null, "The client assertion was already used.");
        }

        var runId = validated.TryGetPayloadValue<string>("run_id", out var run) && !string.IsNullOrWhiteSpace(run) ? run : null;
        if (deployKey == null)
        {
            return (new Caller(AuthSettings.AdminKeyId, null, true, [], runId == null ? null : $"admin/{runId}"), null);
        }

        await this.accounts.TouchDeployKeyAsync(deployKey.Id, cancellationToken).ConfigureAwait(false);
        var claims = await this.accounts.ListClaimsAsync(deployKey.AccountId, cancellationToken).ConfigureAwait(false);
        var grants = new List<Grant>();
        foreach (var value in deployKey.Patterns)
        {
            // A key only keeps the patterns its account still has a claim for.
            if (ClaimPattern.TryParse(value, this.ecosystems, out var pattern, out _) && claims.Any(x => x.Pattern.Covers(pattern)))
            {
                // A key that may allocate stable versions may also bump; trust policies say so separately.
                grants.Add(new Grant(pattern, deployKey.AllowStable, deployKey.AllowPrerelease, deployKey.AllowStable));
            }
        }

        // The run ID is self-reported, so it is scoped to the key (plan §7.2): one key per pipeline.
        return (new Caller($"deploy-key:{deployKey.Id}", deployKey.AccountId, false, grants, runId == null ? null : $"{deployKey.Id}/{runId}"), null);
    }

    private static bool IsAllowed(IPAddress? address, IReadOnlyList<string> networks)
    {
        if (address == null)
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return networks.Any(x => IPNetwork.TryParse(x, out var network) && network.Contains(address));
    }
}
