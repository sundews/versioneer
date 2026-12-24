// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LeaseEndpoints.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Api;

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Versioneer.Domain.Leases;
using Versioneer.Domain.Versioning;
using Versioneer.Server.Auth;

/// <summary>The <c>/v1/packages/{ecosystem}/{name}/leases</c> endpoints (ADR 0022).</summary>
internal static class LeaseEndpoints
{
    /// <summary>Maps the endpoints.</summary>
    /// <param name="app">The route builder.</param>
    public static void MapLeaseEndpoints(this IEndpointRouteBuilder app)
    {
        var leases = app.MapGroup("/v1/packages/{ecosystem}/{name}/leases").AddEndpointFilter<ProblemFilter>().WithTags("Leases");

        leases.MapPost(string.Empty, TakeAsync)
            .WithSummary("Takes the package's lease: joins the waiting line, first come, first served. Workload identities (OIDC) only.")
            .Produces<LeaseResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden);
        leases.MapGet("/{id:guid}", PollAsync)
            .WithSummary("Gets a lease and its place in line; polling keeps a waiting entry in line and a held lease alive.")
            .Produces<LeaseResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);
        leases.MapPost("/{id:guid}/renew", RenewAsync)
            .WithSummary("Renews a live lease; 410 LeaseEnded once it has ended or lapsed.")
            .Produces<LeaseResponse>()
            .ProducesProblem(StatusCodes.Status410Gone);
        leases.MapDelete("/{id:guid}", ReleaseAsync)
            .WithSummary("Releases a lease; an ended or unknown lease is fine (204).")
            .Produces(StatusCodes.Status204NoContent);
    }

    /// <summary>Converts a lease to its response.</summary>
    /// <param name="view">The lease and its place in line.</param>
    /// <returns>The response.</returns>
    internal static LeaseResponse ToResponse(LeaseView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var lease = view.Lease;
        return new LeaseResponse(
            lease.Id,
            lease.State.ToString().ToLowerInvariant(),
            view.Position,
            lease.Fence,
            lease.ExpiresAt,
            lease.HoldUntil,
            lease.EndReason?.ToString().ToLowerInvariant());
    }

    private static LeaseHolder Holder(Caller caller) => new(caller.Subject, caller.WorkloadRepository, caller.RunIdentity, caller.IsAdmin);

    /// <summary>
    /// The commit of a request (ADR 0021, ADR 0022): the body's, which must match the OIDC token's <c>sha</c> when the
    /// token has one (<c>CommitMismatch</c> otherwise); without one, the token's.
    /// </summary>
    private static string? Commit(Caller caller, string? fromBody)
    {
        var commit = CommitSha.Normalize(fromBody);
        if (commit != null && caller.Commit != null && !string.Equals(commit, caller.Commit, StringComparison.Ordinal))
        {
            throw new VersioningException(
                VersioningError.CommitMismatch,
                $"The commit {commit} isn't the commit {caller.Commit} of the CI's OIDC token: build and version the commit the job checked out, or leave out the commit.");
        }

        return commit ?? caller.Commit;
    }

    private static async Task<IResult> TakeAsync(
        string ecosystem,
        string name,
        LeaseBody body,
        HttpContext http,
        LeaseService leases,
        CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        if (!caller.IsAuthenticated)
        {
            return Problems.Unauthorized();
        }

        if (caller.WorkloadRepository == null)
        {
            throw new VersioningException(
                VersioningError.LeaseRequiresWorkload,
                "Only a CI job's workload identity (OIDC, trusted publishing) takes a package's lease.");
        }

        if (!caller.CanLease(ecosystem, name))
        {
            return Problems.Forbidden($"The token doesn't allow stable versions of {ecosystem}/{name}.");
        }

        var commit = Commit(caller, body.Commit);

        // The token's run identifies the holder (plan §3.4). A token without a run (Entra, a generic issuer without a
        // runId claim) holds the lease by its subject alone: every later request (poll, renew, release) only has the
        // token to go by, so the body's run ID can't stand in for it.
        var holder = Holder(caller);
        var view = await leases.TakeAsync(
            new TakeLeaseRequest(ecosystem, name, holder, body.Stage, commit, body.RunAttempt, body.HoldSeconds, caller.AccountId),
            cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(ToResponse(view));
    }

    private static async Task<IResult> PollAsync(string ecosystem, string name, Guid id, HttpContext http, LeaseService leases, CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        return caller.IsAuthenticated
            ? TypedResults.Ok(ToResponse(await leases.PollAsync(ecosystem, name, id, Holder(caller), cancellationToken).ConfigureAwait(false)))
            : Problems.Unauthorized();
    }

    private static async Task<IResult> RenewAsync(string ecosystem, string name, Guid id, HttpContext http, LeaseService leases, CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        return caller.IsAuthenticated
            ? TypedResults.Ok(ToResponse(await leases.RenewAsync(ecosystem, name, id, Holder(caller), cancellationToken).ConfigureAwait(false)))
            : Problems.Unauthorized();
    }

    private static async Task<IResult> ReleaseAsync(string ecosystem, string name, Guid id, HttpContext http, LeaseService leases, CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        if (!caller.IsAuthenticated)
        {
            return Problems.Unauthorized();
        }

        await leases.ReleaseAsync(ecosystem, name, id, Holder(caller), cancellationToken).ConfigureAwait(false);
        return TypedResults.NoContent();
    }
}
