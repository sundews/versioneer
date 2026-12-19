// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TrustEndpoints.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Api;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Management;
using Versioneer.Domain.Trust;
using Versioneer.Infrastructure.Accounts;
using Versioneer.Server.Auth;
using Versioneer.Server.Auth.Oidc;

/// <summary>Trust policies for OIDC trusted publishing (plan §7.1). Until sign-in arrives (Phase 7) the bootstrap admin manages them.</summary>
internal static partial class TrustEndpoints
{
    /// <summary>Maps the endpoints.</summary>
    /// <param name="app">The route builder.</param>
    public static void MapTrustEndpoints(this IEndpointRouteBuilder app)
    {
        var policies = app.MapGroup("/v1/accounts/{account}/trust-policies").AddEndpointFilter<ProblemFilter>().WithTags("Trust");
        policies.MapGet("/", ListAsync).WithSummary("Lists the account's trust policies and the IDs pinned for them.").Produces<IReadOnlyList<TrustPolicyResponse>>();
        policies.MapPut("/", ApplyAsync)
            .WithSummary("Sets the trust policies of one pattern, as `vnr trust apply` does: creates or updates them by name, deletes the pattern's others, and claims the pattern. Admin.")
            .Produces<IReadOnlyList<TrustPolicyResponse>>();
        policies.MapDelete("/{name}", DeleteAsync).WithSummary("Deletes a trust policy. Admin.").Produces(StatusCodes.Status204NoContent);
    }

    private static async Task<IResult> ListAsync(string account, HttpContext http, AccountStore store, CancellationToken cancellationToken)
    {
        var (record, problem) = await AccountEndpoints.OwnAccountAsync(account, http, store, cancellationToken).ConfigureAwait(false);
        if (problem != null)
        {
            return problem;
        }

        var policies = await store.ListTrustPoliciesAsync(record!.Id, cancellationToken).ConfigureAwait(false);
        var pins = await store.ListTrustPinsAsync([record.Id], null, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(policies.Select(x => ToResponse(x, pins)).ToList());
    }

    private static async Task<IResult> ApplyAsync(string account, ApplyTrustBody body, HttpContext http, AccountStore store, OidcSettings oidc, EcosystemRegistry ecosystems, CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        if (Problems.RequireAdmin(caller) is { } problem)
        {
            return problem;
        }

        var record = await store.GetAccountAsync(account, cancellationToken).ConfigureAwait(false);
        var pattern = AccountEndpoints.ParsePattern(body.Package, ecosystems);
        var policies = (body.Policies ?? []).Select(x => Parse(x, oidc)).ToList();
        var applied = await store.ApplyTrustPoliciesAsync(record.Id, pattern, policies, body.AllowProtected ?? false, caller.Subject, cancellationToken).ConfigureAwait(false);
        var pins = await store.ListTrustPinsAsync([record.Id], null, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(applied.Select(x => ToResponse(x, pins)).ToList());
    }

    private static async Task<IResult> DeleteAsync(string account, string name, HttpContext http, AccountStore store, CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        if (Problems.RequireAdmin(caller) is { } problem)
        {
            return problem;
        }

        var record = await store.GetAccountAsync(account, cancellationToken).ConfigureAwait(false);
        await store.DeleteTrustPolicyAsync(record.Id, name, caller.Subject, cancellationToken).ConfigureAwait(false);
        return TypedResults.NoContent();
    }

    private static NewTrustPolicy Parse(TrustPolicyBody body, OidcSettings oidc)
    {
        var name = body.Name?.Trim();
        if (string.IsNullOrEmpty(name) || !PolicyName().IsMatch(name))
        {
            throw new ManagementException(ManagementError.InvalidRequest, $"'{body.Name}': a policy name has 1–100 letters, digits, '.', '_' or '-'.");
        }

        if (oidc.Named(body.Issuer) == null)
        {
            var known = oidc.Issuers.Count == 0 ? "none is configured" : "use " + string.Join(", ", oidc.Issuers.Select(x => x.Name));
            throw new ManagementException(ManagementError.InvalidRequest, $"Policy '{name}': the server has no issuer named '{body.Issuer}' ({known}).");
        }

        var match = body.Match ?? throw new ManagementException(ManagementError.InvalidRequest, $"Policy '{name}' needs 'match' with at least a repository.");
        if (!TrustPolicyMatch.TryCreate(match.Repository, match.Workflows, match.Refs, match.Environments, out var policyMatch, out var error))
        {
            throw new ManagementException(ManagementError.InvalidRequest, $"Policy '{name}': {error}");
        }

        var allow = body.Allow ?? [];
        if (allow.Count == 0 || allow.Any(x => x is not ("stable" or "prerelease" or "bump")))
        {
            throw new ManagementException(ManagementError.InvalidRequest, $"Policy '{name}': 'allow' takes stable, prerelease and/or bump.");
        }

        return new NewTrustPolicy(
            name,
            body.Issuer!,
            policyMatch,
            allow.Contains("stable"),
            allow.Contains("prerelease"),
            allow.Contains("bump"),
            Empty(match.RepositoryId),
            Empty(match.OwnerId));
    }

    private static string? Empty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static TrustPolicyResponse ToResponse(TrustPolicyRecord policy, IReadOnlyList<TrustPin> pins)
    {
        var owner = policy.Match.Owner?.ToLowerInvariant();
        var own = pins
            .Where(x => x.AccountId == policy.AccountId && x.Issuer == policy.Issuer)
            .Where(x => (x.Kind == TrustPin.OwnerKind && x.Path == owner) || (x.Kind == TrustPin.RepositoryKind && Glob.IsMatch(policy.Match.Repository, x.Path, ignoreCase: true)))
            .ToList();
        var allow = new List<string>();
        if (policy.AllowStable)
        {
            allow.Add("stable");
        }

        if (policy.AllowPrerelease)
        {
            allow.Add("prerelease");
        }

        if (policy.AllowBump)
        {
            allow.Add("bump");
        }

        return new TrustPolicyResponse(
            policy.Name,
            policy.Pattern.ToString(),
            policy.Issuer,
            new TrustMatchBody(
                policy.Match.Repository,
                policy.Match.IsExactRepository ? own.FirstOrDefault(x => x.Kind == TrustPin.RepositoryKind)?.Id : null,
                own.FirstOrDefault(x => x.Kind == TrustPin.OwnerKind)?.Id,
                policy.Match.Workflows,
                policy.Match.Refs,
                policy.Match.Environments),
            allow,
            [.. own.Select(x => new TrustPinResponse(x.Kind, x.Path, x.Id, x.PinnedAt))],
            policy.CreatedAt,
            policy.UpdatedAt);
    }

    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex PolicyName();
}
