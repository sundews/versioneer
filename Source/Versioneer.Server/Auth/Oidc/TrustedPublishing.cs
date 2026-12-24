// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TrustedPublishing.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Auth.Oidc;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Versioneer.Domain.Names;
using Versioneer.Domain.Trust;
using Versioneer.Domain.Versioning;
using Versioneer.Infrastructure.Accounts;

/// <summary>
/// The token-exchange grant (RFC 8693, plan §7.1): validates a CI job's OIDC token against a trusted issuer, maps its
/// claims, and grants what the trust policies matching the job allow. Owner and repository IDs are checked against
/// the pinned ones, and pinned on first use.
/// </summary>
internal sealed partial class TrustedPublishing
{
    private static readonly string[] Algorithms =
    [
        SecurityAlgorithms.RsaSha256,
        SecurityAlgorithms.RsaSha384,
        SecurityAlgorithms.RsaSha512,
        SecurityAlgorithms.RsaSsaPssSha256,
        SecurityAlgorithms.EcdsaSha256,
        SecurityAlgorithms.EcdsaSha384,
    ];

    private readonly OidcSettings settings;
    private readonly OidcKeys keys;
    private readonly AccountStore accounts;
    private readonly ILogger logger;
    private readonly JsonWebTokenHandler handler = new();

    /// <summary>Initializes a new instance of the <see cref="TrustedPublishing"/> class.</summary>
    /// <param name="settings">The OIDC settings.</param>
    /// <param name="keys">The issuers' keys.</param>
    /// <param name="accounts">The account store.</param>
    /// <param name="logger">The logger.</param>
    public TrustedPublishing(OidcSettings settings, OidcKeys keys, AccountStore accounts, ILogger<TrustedPublishing> logger)
    {
        this.settings = settings;
        this.keys = keys;
        this.accounts = accounts;
        this.logger = logger;
    }

    /// <summary>Exchanges an OIDC token for a caller.</summary>
    /// <param name="subjectToken">The OIDC token.</param>
    /// <param name="serverAudience">The server's own audience: the public URL, or the request's base URL.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The caller, or why the token was rejected.</returns>
    /// <exception cref="OidcUnavailableException">The issuer's keys can't be read.</exception>
    public async Task<(Caller? Caller, string? Error)> ExchangeAsync(string subjectToken, string serverAudience, CancellationToken cancellationToken)
    {
        JsonWebToken token;
        try
        {
            token = this.handler.ReadJsonWebToken(subjectToken);
        }
        catch (ArgumentException)
        {
            return (null, "The subject token isn't a JWT.");
        }

        var issuer = this.settings.Find(token.Issuer);
        if (issuer == null)
        {
            return (null, $"This server doesn't trust the issuer '{token.Issuer}'.");
        }

        var audience = issuer.Audience ?? this.settings.Audience ?? serverAudience.TrimEnd('/');
        var signingKeys = await this.keys.GetAsync(issuer, token.Kid, cancellationToken).ConfigureAwait(false);
        var result = await this.handler.ValidateTokenAsync(subjectToken, new TokenValidationParameters
        {
            ValidIssuer = token.Issuer,
            ValidAudiences = [audience, audience + "/"],
            IssuerSigningKeys = signingKeys,
            ValidAlgorithms = Algorithms,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.FromSeconds(60),
        }).ConfigureAwait(false);
        if (!result.IsValid)
        {
            var reason = result.Exception switch
            {
                SecurityTokenInvalidAudienceException => $"its audience isn't {audience}. Request the token for that audience.",
                SecurityTokenExpiredException => "it has expired.",
                SecurityTokenNotYetValidException => "it isn't valid yet.",
                SecurityTokenSignatureKeyNotFoundException or SecurityTokenInvalidSignatureException => "its signature doesn't match the issuer's keys.",
                _ => result.Exception?.Message ?? "signature, audience or lifetime.",
            };
            return (null, $"The {issuer.Name} token is invalid: {reason}");
        }

        var validated = (JsonWebToken)result.SecurityToken;
        if (!ClaimMappings.TryMap(issuer, validated, out var identity, out var mapError))
        {
            return (null, mapError);
        }

        var matching = (await this.accounts.FindTrustPoliciesAsync(issuer.Name, cancellationToken).ConfigureAwait(false))
            .Where(x => x.Match.Matches(identity))
            .ToList();
        var description = identity.Describe();
        if (matching.Count == 0)
        {
            LogNoPolicy(this.logger, description);
            return (null, $"No trust policy matches {description}.");
        }

        var pins = await this.accounts.ListTrustPinsAsync([.. matching.Select(x => x.AccountId).Distinct()], issuer.Name, cancellationToken).ConfigureAwait(false);
        string? pinError = null;
        var accepted = matching.Where(x => PinsAgree(x.AccountId, pins, identity, ref pinError)).ToList();
        if (accepted.Count == 0)
        {
            LogPinMismatch(this.logger, description, pinError!);
            return (null, pinError);
        }

        // Before the token counts as used: a path or ID that can't be pinned.
        if (Pinnable(identity).Any(x => x.Path.Length > AccountStore.MaxRepositoryLength || x.Id?.Length > AccountStore.MaxPinnedIdLength))
        {
            return (null, $"The token's repository or owner has more than {AccountStore.MaxRepositoryLength} characters, or an ID more than {AccountStore.MaxPinnedIdLength}.");
        }

        // RFC 8693 tokens are accepted once, like client assertions; a token without an ID is identified by its hash.
        var jti = validated.Id;
        if (string.IsNullOrEmpty(jti))
        {
            jti = validated.TryGetClaim("uti", out var uti) && uti.Value.Length > 0 ? uti.Value : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(subjectToken)));
        }

        if (!await this.accounts.UseAssertionAsync(issuer.Issuer, jti, validated.ValidTo, cancellationToken).ConfigureAwait(false))
        {
            return (null, "The subject token was already exchanged. Request a new one from the CI system.");
        }

        var subject = $"{Caller.WorkloadPrefix}{issuer.Name}:{identity.Repository}";
        var grants = new Dictionary<ClaimPattern, Grant>();
        foreach (var accountId in accepted.Select(x => x.AccountId).Distinct())
        {
            if (!await this.PinOnFirstUseAsync(accountId, pins, identity, subject, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            var claims = await this.accounts.ListClaimsAsync(accountId, cancellationToken).ConfigureAwait(false);
            foreach (var policy in accepted.Where(x => x.AccountId == accountId && claims.Any(c => c.Pattern.Covers(x.Pattern))))
            {
                var grant = new Grant(policy.Pattern, policy.AllowStable, policy.AllowPrerelease, policy.AllowBump);
                grants[policy.Pattern] = grants.TryGetValue(policy.Pattern, out var existing) ? existing.Or(grant) : grant;
            }
        }

        if (grants.Count == 0)
        {
            return (null, $"The trust policies matching {description} no longer have a claim for their names.");
        }

        var accountIds = accepted.Select(x => x.AccountId).Distinct().ToList();
        var runIdentity = identity.RunId == null ? null : $"oidc:{issuer.Name}:{identity.RepositoryId ?? identity.Repository.ToLowerInvariant()}/{identity.RunId}";

        // The commit the job runs on, which the server records with its leases (ADR 0022); a malformed claim is ignored.
        var commit = CommitSha.TryNormalize(identity.Commit, out var sha) ? sha : null;
        return (new Caller(subject, accountIds.Count == 1 ? accountIds[0] : null, false, [.. grants.Values], runIdentity, commit), null);
    }

    private static bool PinsAgree(long accountId, IReadOnlyList<TrustPin> pins, WorkloadIdentity identity, ref string? error)
    {
        foreach (var (kind, path, id) in Pinnable(identity))
        {
            var pin = pins.FirstOrDefault(x => x.AccountId == accountId && x.Kind == kind && string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
            if (pin != null && pin.Id != id)
            {
                error = id == null
                    ? $"The token has no {kind} ID, but {path} is pinned to {pin.Id}."
                    : $"The {kind} {path} has the ID {id}, but the trust policy is pinned to {pin.Id}: it may have been deleted and recreated. "
                      + "If that was intended, apply the policy again with the new ID.";
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<(string Kind, string Path, string? Id)> Pinnable(WorkloadIdentity identity)
    {
        if (identity.Owner != null)
        {
            yield return (TrustPin.OwnerKind, identity.Owner, identity.OwnerId);
        }

        yield return (TrustPin.RepositoryKind, identity.Repository, identity.RepositoryId);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Token exchange refused: no trust policy matches {Identity}.")]
    private static partial void LogNoPolicy(ILogger logger, string identity);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Token exchange refused for {Identity}: {Reason}")]
    private static partial void LogPinMismatch(ILogger logger, string identity, string reason);

    private async Task<bool> PinOnFirstUseAsync(long accountId, IReadOnlyList<TrustPin> pins, WorkloadIdentity identity, string actor, CancellationToken cancellationToken)
    {
        foreach (var (kind, path, id) in Pinnable(identity))
        {
            if (id == null || pins.Any(x => x.AccountId == accountId && x.Kind == kind && string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            // Another instance may pin the same path at the same moment; both then agree on the stored ID.
            if (await this.accounts.PinOnFirstUseAsync(accountId, identity.Issuer, kind, path, id, actor, cancellationToken).ConfigureAwait(false) != id)
            {
                return false;
            }
        }

        return true;
    }
}
