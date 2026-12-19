// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AccountEndpoints.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Api;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Management;
using Versioneer.Domain.Names;
using Versioneer.Domain.Versioning;
using Versioneer.Infrastructure.Accounts;
using Versioneer.Server.Auth;

/// <summary>
/// Accounts, claims, deploy keys and the audit log (plan §9). Until sign-in arrives (Phase 7) the bootstrap admin
/// manages them; a deploy key may read its own account's claims and keys.
/// </summary>
internal static class AccountEndpoints
{
    /// <summary>The longest a deploy key may be valid.</summary>
    public static readonly TimeSpan MaxDeployKeyLifetime = TimeSpan.FromDays(731);

    /// <summary>Maps the endpoints.</summary>
    /// <param name="app">The route builder.</param>
    public static void MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        var accounts = app.MapGroup("/v1/accounts").AddEndpointFilter<ProblemFilter>().WithTags("Accounts");
        accounts.MapPost("/", CreateAccountAsync).WithSummary("Creates an account. Admin.").Produces<AccountResponse>(StatusCodes.Status201Created);
        accounts.MapGet("/", ListAccountsAsync).WithSummary("Lists accounts. Admin.").Produces<IReadOnlyList<AccountResponse>>();

        var account = accounts.MapGroup("/{account}");
        account.MapGet("/claims", ListClaimsAsync).WithSummary("Lists the account's claims.").Produces<IReadOnlyList<ClaimResponse>>();
        account.MapPost("/claims", CreateClaimAsync).WithSummary("Claims a name or prefix for the account (plan §6.2). Admin.").Produces<ClaimResponse>(StatusCodes.Status201Created);
        account.MapPatch("/claims/{id:long}", PatchClaimAsync).WithSummary("Sets a claim's default scheme. Admin.").Produces<ClaimResponse>();
        account.MapGet("/deploy-keys", ListDeployKeysAsync).WithSummary("Lists the account's deploy keys.").Produces<IReadOnlyList<DeployKeyResponse>>();
        account.MapPost("/deploy-keys", CreateDeployKeyAsync).WithSummary("Adds a deploy key and claims its patterns (plan §7.2). Admin.").Produces<DeployKeyResponse>(StatusCodes.Status201Created);
        account.MapDelete("/deploy-keys/{id}", RevokeDeployKeyAsync).WithSummary("Revokes a deploy key. Admin.").Produces(StatusCodes.Status204NoContent);

        app.MapGet("/v1/audit", ListAuditAsync).AddEndpointFilter<ProblemFilter>().WithTags("Accounts")
            .WithSummary("Lists audit events, newest first. Admin.").Produces<IReadOnlyList<AuditEvent>>();
    }

    /// <summary>Gets an account the caller may read: the admin any, a deploy key or CI job its own.</summary>
    /// <param name="account">The account's name.</param>
    /// <param name="http">The request.</param>
    /// <param name="store">The account store.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The account, or a problem.</returns>
    internal static async Task<(AccountRecord? Account, IResult? Problem)> OwnAccountAsync(string account, HttpContext http, AccountStore store, CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        if (!caller.IsAuthenticated)
        {
            return (null, Problems.Unauthorized());
        }

        var record = await store.FindAccountAsync(account, cancellationToken).ConfigureAwait(false);
        if (record == null || (!caller.IsAdmin && caller.AccountId != record.Id))
        {
            return (null, Problems.Create(StatusCodes.Status404NotFound, nameof(ManagementError.AccountNotFound), $"There is no account named '{account}'."));
        }

        return (record, null);
    }

    /// <summary>Parses a claim pattern.</summary>
    /// <param name="value">The value, e.g. <c>nuget/Sundew*</c>.</param>
    /// <param name="ecosystems">The ecosystems.</param>
    /// <returns>The pattern.</returns>
    /// <exception cref="ManagementException">The pattern is invalid.</exception>
    internal static ClaimPattern ParsePattern(string? value, EcosystemRegistry ecosystems) =>
        ClaimPattern.TryParse(value, ecosystems, out var pattern, out var error) ? pattern : throw new ManagementException(ManagementError.InvalidPattern, error);

    private static async Task<IResult> CreateAccountAsync(CreateAccountBody body, HttpContext http, AccountStore store, CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        if (Problems.RequireAdmin(caller) is { } problem)
        {
            return problem;
        }

        var account = await store.CreateAccountAsync(body.Name ?? string.Empty, body.Kind ?? "organization", caller.Subject, cancellationToken).ConfigureAwait(false);
        return TypedResults.Created($"/v1/accounts/{account.Name}", ToResponse(account));
    }

    private static async Task<IResult> ListAccountsAsync(HttpContext http, AccountStore store, CancellationToken cancellationToken)
    {
        if (Problems.RequireAdmin(Caller.Of(http)) is { } problem)
        {
            return problem;
        }

        return TypedResults.Ok((await store.ListAccountsAsync(cancellationToken).ConfigureAwait(false)).Select(ToResponse).ToList());
    }

    private static async Task<IResult> ListClaimsAsync(string account, HttpContext http, AccountStore store, CancellationToken cancellationToken)
    {
        var (record, problem) = await OwnAccountAsync(account, http, store, cancellationToken).ConfigureAwait(false);
        return problem ?? TypedResults.Ok((await store.ListClaimsAsync(record!.Id, cancellationToken).ConfigureAwait(false)).Select(ToResponse).ToList());
    }

    private static async Task<IResult> CreateClaimAsync(string account, CreateClaimBody body, HttpContext http, AccountStore store, EcosystemRegistry ecosystems, CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        if (Problems.RequireAdmin(caller) is { } problem)
        {
            return problem;
        }

        var record = await store.GetAccountAsync(account, cancellationToken).ConfigureAwait(false);
        var pattern = ParsePattern(body.Pattern, ecosystems);
        var claim = await store.AddClaimAsync(record.Id, pattern, ParseDefaultScheme(body.DefaultScheme, pattern, ecosystems), body.AllowProtected ?? false, caller.Subject, cancellationToken).ConfigureAwait(false);
        return TypedResults.Created($"/v1/accounts/{record.Name}/claims/{claim.Id}", ToResponse(claim));
    }

    private static async Task<IResult> PatchClaimAsync(string account, long id, PatchClaimBody body, HttpContext http, AccountStore store, EcosystemRegistry ecosystems, CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        if (Problems.RequireAdmin(caller) is { } problem)
        {
            return problem;
        }

        var record = await store.GetAccountAsync(account, cancellationToken).ConfigureAwait(false);
        var claim = (await store.ListClaimsAsync(record.Id, cancellationToken).ConfigureAwait(false)).FirstOrDefault(x => x.Id == id)
            ?? throw new ManagementException(ManagementError.ClaimNotFound, $"{record.Name} has no claim {id}.");
        var scheme = ParseDefaultScheme(body.DefaultScheme, claim.Pattern, ecosystems);
        return TypedResults.Ok(ToResponse(await store.SetDefaultSchemeAsync(record.Id, id, scheme, caller.Subject, cancellationToken).ConfigureAwait(false)));
    }

    private static async Task<IResult> ListDeployKeysAsync(string account, HttpContext http, AccountStore store, CancellationToken cancellationToken)
    {
        var (record, problem) = await OwnAccountAsync(account, http, store, cancellationToken).ConfigureAwait(false);
        return problem ?? TypedResults.Ok((await store.ListDeployKeysAsync(record!.Id, cancellationToken).ConfigureAwait(false)).Select(ToResponse).ToList());
    }

    private static async Task<IResult> CreateDeployKeyAsync(string account, CreateDeployKeyBody body, HttpContext http, AccountStore store, EcosystemRegistry ecosystems, CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        if (Problems.RequireAdmin(caller) is { } problem)
        {
            return problem;
        }

        if (string.IsNullOrWhiteSpace(body.Name) || body.Name.Length > 100)
        {
            throw new ManagementException(ManagementError.InvalidRequest, "'name' is required (at most 100 characters).");
        }

        if (!EcKeys.TryParsePublicKey(body.PublicKey, out var spki, out var keyError))
        {
            throw new ManagementException(ManagementError.InvalidPublicKey, keyError);
        }

        if (body.Patterns is not { Count: > 0 })
        {
            throw new ManagementException(ManagementError.InvalidRequest, "'patterns' needs at least one pattern, e.g. nuget/Sundew*.");
        }

        var allow = body.Allow ?? ["stable", "prerelease"];
        if (allow.Count == 0 || allow.Any(x => x is not ("stable" or "prerelease")))
        {
            throw new ManagementException(ManagementError.InvalidRequest, "'allow' takes stable and/or prerelease.");
        }

        var now = DateTime.UtcNow;
        if (body.ExpiresAt is not { } expiresAt || expiresAt.ToUniversalTime() <= now || expiresAt.ToUniversalTime() > now + MaxDeployKeyLifetime)
        {
            throw new ManagementException(ManagementError.InvalidRequest, "'expiresAt' is mandatory: a time in the future, at most two years ahead.");
        }

        if (body.AllowedNetworks?.FirstOrDefault(x => !IPNetwork.TryParse(x, out _)) is { } badNetwork)
        {
            throw new ManagementException(ManagementError.InvalidRequest, $"'{badNetwork}' isn't a CIDR range, e.g. 10.20.0.0/16.");
        }

        var record = await store.GetAccountAsync(account, cancellationToken).ConfigureAwait(false);
        var key = new NewDeployKey(
            body.Name,
            Convert.ToBase64String(spki),
            [.. body.Patterns.Select(x => ParsePattern(x, ecosystems)).Distinct()],
            allow.Contains("stable"),
            allow.Contains("prerelease"),
            body.AllowedNetworks is { Count: > 0 } networks ? networks : null,
            expiresAt.ToUniversalTime());
        var created = await store.CreateDeployKeyAsync(record.Id, key, body.AllowProtected ?? false, caller.Subject, cancellationToken).ConfigureAwait(false);
        return TypedResults.Created($"/v1/accounts/{record.Name}/deploy-keys/{created.Id}", ToResponse(created));
    }

    private static async Task<IResult> RevokeDeployKeyAsync(string account, string id, HttpContext http, AccountStore store, CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        if (Problems.RequireAdmin(caller) is { } problem)
        {
            return problem;
        }

        var record = await store.GetAccountAsync(account, cancellationToken).ConfigureAwait(false);
        await store.RevokeDeployKeyAsync(record.Id, id, caller.Subject, cancellationToken).ConfigureAwait(false);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> ListAuditAsync(string? target, int? limit, HttpContext http, AuditLog audit, CancellationToken cancellationToken)
    {
        if (Problems.RequireAdmin(Caller.Of(http)) is { } problem)
        {
            return problem;
        }

        return TypedResults.Ok(await audit.ListAsync(target, limit ?? 100, cancellationToken).ConfigureAwait(false));
    }

    private static VersioningScheme? ParseDefaultScheme(string? value, ClaimPattern pattern, EcosystemRegistry ecosystems)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!VersioningScheme.TryParse(value, out var scheme, out var error))
        {
            throw new ManagementException(ManagementError.InvalidRequest, error);
        }

        if (pattern.Ecosystem != ClaimPattern.AllEcosystems && ecosystems.TryGet(pattern.Ecosystem, out var ecosystem) && !ecosystem.SupportsScheme(scheme))
        {
            throw new ManagementException(ManagementError.InvalidRequest, $"{ecosystem.Name} doesn't support {scheme}.");
        }

        return scheme;
    }

    private static List<string> Allowed(DeployKeyRecord key)
    {
        var allow = new List<string>();
        if (key.AllowStable)
        {
            allow.Add("stable");
        }

        if (key.AllowPrerelease)
        {
            allow.Add("prerelease");
        }

        return allow;
    }

    private static AccountResponse ToResponse(AccountRecord account) => new(account.Name, account.Kind, account.CreatedAt);

    private static ClaimResponse ToResponse(ClaimRecord claim) => new(claim.Id, claim.Pattern.ToString(), claim.DefaultScheme, claim.ProtectedOverride, claim.CreatedAt);

    private static DeployKeyResponse ToResponse(DeployKeyRecord key) => new(
        key.Id,
        key.Name,
        key.Patterns,
        Allowed(key),
        key.AllowedNetworks,
        key.ExpiresAt,
        key.CreatedAt,
        key.RevokedAt,
        key.LastUsedAt);
}
