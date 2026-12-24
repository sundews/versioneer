// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AccountEndpoints.cs" company="Sundews">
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
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Management;
using Versioneer.Domain.Names;
using Versioneer.Infrastructure.Accounts;
using Versioneer.Server.Auth;

/// <summary>
/// Accounts, claims and the audit log (plan §9). Until sign-in arrives (Phase 7) the bootstrap admin manages them; a CI
/// job may read its own account's claims.
/// </summary>
internal static class AccountEndpoints
{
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

        app.MapGet("/v1/audit", ListAuditAsync).AddEndpointFilter<ProblemFilter>().WithTags("Accounts")
            .WithSummary("Lists audit events, newest first. Admin.").Produces<IReadOnlyList<AuditEvent>>();
    }

    /// <summary>Gets an account the caller may read: the admin any, a CI job its own.</summary>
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
        var claim = await store.AddClaimAsync(record.Id, pattern, body.AllowProtected ?? false, caller.Subject, cancellationToken).ConfigureAwait(false);
        return TypedResults.Created($"/v1/accounts/{record.Name}/claims/{claim.Id}", ToResponse(claim));
    }

    private static async Task<IResult> ListAuditAsync(string? target, int? limit, HttpContext http, AuditLog audit, CancellationToken cancellationToken)
    {
        if (Problems.RequireAdmin(Caller.Of(http)) is { } problem)
        {
            return problem;
        }

        return TypedResults.Ok(await audit.ListAsync(target, limit ?? 100, cancellationToken).ConfigureAwait(false));
    }

    private static AccountResponse ToResponse(AccountRecord account) => new(account.Name, account.Kind, account.CreatedAt);

    private static ClaimResponse ToResponse(ClaimRecord claim) => new(claim.Id, claim.Pattern.ToString(), claim.ProtectedOverride, claim.CreatedAt);
}
