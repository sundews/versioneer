// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PackageEndpoints.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Api;

using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Versioning;
using Versioneer.Infrastructure.Accounts;
using Versioneer.Infrastructure.Packages;
using Versioneer.Server.Auth;
using Versioneer.Server.Feeds;

/// <summary><c>POST/GET/PATCH /v1/packages/{ecosystem}/{name}</c> (plan §9).</summary>
internal static class PackageEndpoints
{
    /// <summary>Maps the endpoints.</summary>
    /// <param name="app">The route builder.</param>
    public static void MapPackageEndpoints(this IEndpointRouteBuilder app)
    {
        var package = app.MapGroup("/v1/packages/{ecosystem}/{name}").AddEndpointFilter<ProblemFilter>().WithTags("Packages");
        package.MapPost("/", CreateAsync).WithSummary("Creates a package. Admin.").Produces<PackageResponse>(StatusCodes.Status201Created);
        package.MapGet("/", GetAsync).WithSummary("Gets a package: its scheme and what the scheme allows.").Produces<PackageResponse>();
        package.MapPatch("/", PatchAsync).WithSummary("Changes a package's scheme, line, visibility, rate limit or patch step. Admin.").Produces<PackageResponse>();
    }

    /// <summary>Converts a package for the API.</summary>
    /// <param name="package">The package.</param>
    /// <returns>The response.</returns>
    internal static PackageResponse ToResponse(PackageInfo package) => new(
        package.Ecosystem,
        package.Name,
        package.Scheme?.Name,
        (package.Scheme ?? VersioningScheme.ThreePart).Bumps.Select(x => x.ToString().ToLowerInvariant()).ToList(),
        package.Scheme?.ManualLine ?? true,
        package.CurrentLine?.ToString(),
        package.IsPrivate,
        package.AccountName,
        package.StableAllocationsPerHour,
        package.CreatedAt,
        package.PatchStep);

    private static async Task<IResult> CreateAsync(
        string ecosystem,
        string name,
        CreatePackageBody body,
        HttpContext http,
        NextVersionService service,
        PackageStore packages,
        AccountStore accounts,
        FeedWatcher watcher,
        CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        if (Problems.RequireAdmin(caller) is { } problem)
        {
            return problem;
        }

        var (resolved, key) = service.Resolve(ecosystem, name);
        var scheme = NextVersionService.ParseScheme(body.Scheme, resolved);
        long? accountId = body.Account == null ? null : (await accounts.GetAccountAsync(body.Account, cancellationToken).ConfigureAwait(false)).Id;

        // Like every way of creating a package, with its default expected feeds and their import job (ADR 0017).
        var created = await packages.CreateAsync(key, accountId, scheme, body.IsPrivate ?? false, watcher.DefaultFeeds(key.Ecosystem), caller.Subject, cancellationToken).ConfigureAwait(false);
        return TypedResults.Created($"/v1/packages/{created.Ecosystem}/{created.Name}", ToResponse(created));
    }

    private static async Task<IResult> GetAsync(string ecosystem, string name, HttpContext http, NextVersionService service, PackageStore packages, CancellationToken cancellationToken)
    {
        var (package, problem) = await VersionEndpoints.ReadablePackageAsync(ecosystem, name, http, service, packages, cancellationToken).ConfigureAwait(false);
        return problem ?? TypedResults.Ok(ToResponse(package!));
    }

    private static async Task<IResult> PatchAsync(string ecosystem, string name, PatchPackageBody body, HttpContext http, NextVersionService service, PackageStore packages, CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        if (Problems.RequireAdmin(caller) is { } problem)
        {
            return problem;
        }

        var (resolved, key) = service.Resolve(ecosystem, name);
        Line? line = null;
        if (!string.IsNullOrEmpty(body.Line))
        {
            line = Line.TryParse(body.Line, out var parsed) ? parsed : throw new VersioningException(VersioningError.InvalidRequest, $"'{body.Line}' isn't a line, e.g. 1.2.");
        }

        var update = new PackageUpdate(NextVersionService.ParseScheme(body.Scheme, resolved), line, body.IsPrivate, body.StableAllocationsPerHour, body.PatchStep);
        return TypedResults.Ok(ToResponse(await packages.UpdateAsync(key, update, caller.Subject, cancellationToken).ConfigureAwait(false)));
    }
}
