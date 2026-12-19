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
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Leases;
using Versioneer.Domain.Versioning;
using Versioneer.Feeds;
using Versioneer.Server.Auth;
using Versioneer.Server.Feeds;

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
        leases.MapPut("/{id:guid}/base", SetBaseAsync)
            .WithSummary("Stores the release base on the held lease: the highest stable version on the build's history and its commit, and whether the build is a hotfix of it.")
            .Produces<LeaseResponse>()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status410Gone);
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
            lease.EndReason?.ToString().ToLowerInvariant(),
            lease.BaseSet,
            lease.BaseVersion,
            lease.BaseCommit,
            lease.AllocationId,
            lease.Hotfix,
            view.PatchStep);
    }

    private static LeaseHolder Holder(Caller caller) => new(caller.Subject, caller.WorkloadRepository, caller.RunIdentity, caller.IsAdmin);

    private static async Task<IResult> TakeAsync(
        string ecosystem,
        string name,
        LeaseBody body,
        HttpContext http,
        LeaseService leases,
        NextVersionService versions,
        FeedWatcher watcher,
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
                "Only a CI job's workload identity (OIDC, trusted publishing) takes a package's lease; deploy keys and API keys version without one.");
        }

        if (!caller.CanVersion(ecosystem, name, true))
        {
            return Problems.Forbidden($"The token doesn't allow stable versions of {ecosystem}/{name}.");
        }

        var commit = VersionEndpoints.Commit(caller, body.Commit);

        // The token's run identifies the holder, as it does the allocation (plan §3.4). A token without a run (Entra, a
        // generic issuer without a runId claim) holds the lease by its subject alone: every later request (poll, base,
        // renew, release, the allocation) only has the token to go by, so the body's run ID can't stand in for it.
        var holder = Holder(caller);
        await VersionEndpoints.ImportOnCreationAsync(ecosystem, name, caller, versions, watcher, cancellationToken).ConfigureAwait(false);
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

    private static async Task<IResult> SetBaseAsync(string ecosystem, string name, Guid id, LeaseBaseBody body, HttpContext http, LeaseService leases, CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        return caller.IsAuthenticated
            ? TypedResults.Ok(ToResponse(await leases.SetBaseAsync(ecosystem, name, id, Holder(caller), body.BaseVersion, body.BaseCommit, body.Hotfix ?? false, cancellationToken).ConfigureAwait(false)))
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
