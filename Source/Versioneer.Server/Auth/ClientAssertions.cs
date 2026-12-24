// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ClientAssertions.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Auth;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Versioneer.Infrastructure.Accounts;

/// <summary>
/// Validates client assertions signed with the bootstrap admin key (RFC 7523, plan §7.2): an ES256 JWT with <c>kid</c> =
/// <c>iss</c> = <c>sub</c> = <c>admin</c>, <c>aud</c> = the token endpoint, a lifetime of at most five minutes and a
/// <c>jti</c> that is accepted once. CI jobs exchange their OIDC token instead.
/// </summary>
internal sealed class ClientAssertions
{
    private readonly AccountStore accounts;
    private readonly ECDsaSecurityKey? adminKey;
    private readonly JsonWebTokenHandler handler = new();

    /// <summary>Initializes a new instance of the <see cref="ClientAssertions"/> class.</summary>
    /// <param name="settings">The settings.</param>
    /// <param name="accounts">The account store.</param>
    public ClientAssertions(AuthSettings settings, AccountStore accounts)
    {
        this.accounts = accounts;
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
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The caller, or the reason it was rejected.</returns>
    public async Task<(Caller? Caller, string? Error)> ValidateAsync(string assertion, IReadOnlyList<string> audiences, CancellationToken cancellationToken)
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

        if (keyId != AuthSettings.AdminKeyId)
        {
            return (null, "Unknown key.");
        }

        if (this.adminKey == null)
        {
            return (null, "No admin key is configured.");
        }

        var result = await this.handler.ValidateTokenAsync(assertion, new TokenValidationParameters
        {
            ValidIssuer = keyId,
            ValidAudiences = audiences,
            IssuerSigningKey = this.adminKey,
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

        if (!await this.accounts.UseAssertionAsync(keyId, validated.Id, validated.ValidTo, cancellationToken).ConfigureAwait(false))
        {
            return (null, "The client assertion was already used.");
        }

        return (new Caller(AuthSettings.AdminKeyId, null, true, [], null), null);
    }
}
