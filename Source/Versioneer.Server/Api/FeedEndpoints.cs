// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedEndpoints.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Api;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Management;
using Versioneer.Infrastructure.Feeds;
using Versioneer.Infrastructure.Packages;
using Versioneer.Server.Auth;
using Versioneer.Server.Feeds;

/// <summary>The <c>/v1/packages/{ecosystem}/{name}/feeds</c> endpoints: a package's expected feeds (ADR 0017).</summary>
internal static class FeedEndpoints
{
    /// <summary>Maps the endpoints.</summary>
    /// <param name="app">The route builder.</param>
    public static void MapFeedEndpoints(this IEndpointRouteBuilder app)
    {
        var package = app.MapGroup("/v1/packages/{ecosystem}/{name}").AddEndpointFilter<ProblemFilter>().WithTags("Feeds");
        package.MapGet("/feeds", GetAsync)
            .WithSummary("Lists the feeds the package's versions are expected on (ADR 0017). Readable like the package.")
            .Produces<IReadOnlyList<ExpectedFeed>>()
            .ProducesProblem(StatusCodes.Status404NotFound);
        package.MapPut("/feeds", PutAsync)
            .WithSummary("Replaces the package's expected feeds; an empty list removes them. Creates the package if needed. Admin.")
            .Produces<IReadOnlyList<ExpectedFeed>>()
            .ProducesProblem(StatusCodes.Status400BadRequest);
        package.MapPost("/feeds:sync", SyncAsync)
            .WithSummary("Reads every expected feed now, records what they have and marks the allocations on them seen. Admin.")
            .Produces<FeedSyncResult>()
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    /// <summary>
    /// Checks the feeds of a <c>PUT …/feeds</c> like import sources (ADR 0016) and puts them in their canonical form:
    /// a type that fits the ecosystem (<c>git</c> and <c>file</c> aren't feeds), the URL written one way (the public
    /// registry's when none is given), the name only when it isn't the package's. A feed given twice is one, for the
    /// stages of both.
    /// </summary>
    /// <param name="feeds">The feeds as sent.</param>
    /// <param name="key">The package.</param>
    /// <returns>The feeds.</returns>
    /// <exception cref="ManagementException">A feed is invalid (<see cref="ManagementError.InvalidRequest"/>).</exception>
    internal static IReadOnlyList<ExpectedFeed> Canonical(IReadOnlyList<FeedBody?> feeds, PackageKey key)
    {
        var result = new List<ExpectedFeed>();
        foreach (var item in feeds)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.Type))
            {
                throw new ManagementException(ManagementError.InvalidRequest, "Each feed needs a 'type', e.g. nuget-v3, npm or cargo-sparse.");
            }

            var (source, canonical) = FeedFetcher.Check(new ImportSource(item.Type.Trim(), item.Url, item.Name), key.Ecosystem, key.Name);
            if (source == null)
            {
                throw new ManagementException(ManagementError.InvalidRequest, $"A {canonical.Type} source isn't a feed: it can only be imported (vnr import --from {canonical.Type}).");
            }

            IReadOnlyList<string>? stages = null;
            if (item.Stages != null)
            {
                if (item.Stages.Count == 0 || item.Stages.Any(string.IsNullOrWhiteSpace))
                {
                    throw new ManagementException(ManagementError.InvalidRequest, "A feed's 'stages' must name stages; leave it out for every stage.");
                }

                stages = [.. item.Stages.Select(x => x.Trim()).Distinct(StringComparer.Ordinal)];
            }

            var feed = new ExpectedFeed(canonical.Type, canonical.Url!, canonical.Name, stages);
            var index = result.FindIndex(x => x.Feed == feed.Feed);
            if (index < 0)
            {
                result.Add(feed);
            }
            else if (result[index].Stages is { } before)
            {
                result[index] = result[index] with { Stages = feed.Stages == null ? null : [.. before.Union(feed.Stages, StringComparer.Ordinal)] };
            }
        }

        return result;
    }

    private static async Task<IResult> GetAsync(string ecosystem, string name, HttpContext http, NextVersionService service, PackageStore packages, FeedStore feeds, CancellationToken cancellationToken)
    {
        var (package, problem) = await VersionEndpoints.ReadablePackageAsync(ecosystem, name, http, service, packages, cancellationToken).ConfigureAwait(false);
        if (problem != null)
        {
            return problem;
        }

        return TypedResults.Ok(await feeds.ListExpectedAsync(package!.Id, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<IResult> PutAsync(
        string ecosystem,
        string name,
        FeedsBody body,
        HttpContext http,
        NextVersionService service,
        PackageStore packages,
        FeedStore feeds,
        CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        if (Problems.RequireAdmin(caller) is { } problem)
        {
            return problem;
        }

        if (body.Feeds == null)
        {
            throw new ManagementException(ManagementError.InvalidRequest, "'feeds' is required; send an empty list to remove them all.");
        }

        var (_, key) = service.Resolve(ecosystem, name);
        var expected = Canonical(body.Feeds, key);

        // Everything the store checks (the limit too, after merging duplicates) is checked before the package is created,
        // so a rejected request leaves nothing behind.
        FeedStore.Validate(expected);
        if (await packages.FindAsync(key, cancellationToken).ConfigureAwait(false) == null)
        {
            try
            {
                // Like versions:import, a new package gets its claim's default scheme.
                await packages.CreateAsync(key, caller.AccountId, null, false, caller.Subject, cancellationToken).ConfigureAwait(false);
            }
            catch (ManagementException exception) when (exception.Error == ManagementError.PackageExists)
            {
                // Created a moment ago by another request.
            }
        }

        return TypedResults.Ok(await feeds.SetExpectedAsync(key, expected, caller.Subject, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<IResult> SyncAsync(string ecosystem, string name, HttpContext http, NextVersionService service, PackageStore packages, FeedWatcher watcher, CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        if (Problems.RequireAdmin(caller) is { } problem)
        {
            return problem;
        }

        var (_, key) = service.Resolve(ecosystem, name);
        var package = await packages.FindAsync(key, cancellationToken).ConfigureAwait(false)
            ?? throw new ManagementException(ManagementError.PackageNotFound, $"{key} doesn't exist.");
        return TypedResults.Ok(await watcher.SyncAsync(package, cancellationToken).ConfigureAwait(false));
    }
}
