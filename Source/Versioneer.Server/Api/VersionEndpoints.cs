// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersionEndpoints.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Api;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using NuGet.Versioning;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Management;
using Versioneer.Domain.Versioning;
using Versioneer.Feeds;
using Versioneer.Infrastructure.Feeds;
using Versioneer.Infrastructure.Packages;
using Versioneer.Server.Auth;
using Versioneer.Server.Feeds;

/// <summary>The <c>/v1/packages/{ecosystem}/{name}/versions</c> and <c>…/line</c> endpoints (plan §9).</summary>
internal static partial class VersionEndpoints
{
    /// <summary>Maps the endpoints.</summary>
    /// <param name="app">The route builder.</param>
    public static void MapVersionEndpoints(this IEndpointRouteBuilder app)
    {
        var package = app.MapGroup("/v1/packages/{ecosystem}/{name}").AddEndpointFilter<ProblemFilter>().WithTags("Versions");

        package.MapPost("/versions:next", NextAsync)
            .WithSummary("Gets the next version in the package's scheme (ADR 0010).")
            .Produces<NextVersionResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);
        package.MapPost("/versions:record", RecordAsync)
            .WithSummary("Records a stable version the client chose (SPP's forceVersion), so the counter counts it.")
            .Produces<NextVersionResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);
        package.MapPost("/versions:import", ImportAsync)
            .WithSummary("Imports a version list from a registry, git tags or a file (plan §4.1); without versions, the server reads the registry (ADR 0016). Admin.")
            .Produces<ImportResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway);
        package.MapGet("/versions/latest", LatestAsync)
            .WithSummary("Gets the latest version, optionally in one line.")
            .Produces<LatestResponse>();
        package.MapGet("/versions/{version}", GetVersionAsync)
            .WithSummary("Gets what is known about one version: allocated, seen, gap, unknown (on no feed that could be read) or observed; 404 VersionNotFound when Versioneer has never seen it.")
            .Produces<VersionLookup>()
            .ProducesProblem(StatusCodes.Status404NotFound);
        package.MapGet("/versions", ListAsync)
            .WithSummary("Lists allocated versions, newest first; with stable or withCommit, the releases by version with their commits (ADR 0021).")
            .Produces<VersionPage>()
            .ProducesProblem(StatusCodes.Status400BadRequest);
        package.MapGet("/line", GetLineAsync)
            .WithSummary("Gets the current line.")
            .Produces<LineResponse>();
        package.MapPut("/line", SetLineAsync)
            .WithSummary("Sets the current line by hand. Admin; not for calendar schemes.")
            .Produces<LineResponse>();
    }

    /// <summary>Finds a package the caller may read: public packages are readable anonymously (plan §7.4).</summary>
    /// <param name="ecosystem">The ecosystem.</param>
    /// <param name="name">The name.</param>
    /// <param name="http">The request.</param>
    /// <param name="service">The service, to resolve the name.</param>
    /// <param name="packages">The package store.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The package, or a problem.</returns>
    internal static async Task<(PackageInfo? Package, IResult? Problem)> ReadablePackageAsync(
        string ecosystem,
        string name,
        HttpContext http,
        NextVersionService service,
        PackageStore packages,
        CancellationToken cancellationToken)
    {
        var (_, key) = service.Resolve(ecosystem, name);
        var package = await packages.FindAsync(key, cancellationToken).ConfigureAwait(false);
        var caller = Caller.Of(http);
        if (package == null || (package.IsPrivate && !caller.CanRead(package.Ecosystem, package.Name, package.AccountId)))
        {
            // A private package the caller can't read looks the same as a missing one.
            return (null, Problems.Create(StatusCodes.Status404NotFound, nameof(ManagementError.PackageNotFound), $"{key} doesn't exist."));
        }

        return (package, null);
    }

    /// <summary>Syncs a new package's expected feeds before its first version (ADR 0017).</summary>
    /// <param name="ecosystem">The ecosystem.</param>
    /// <param name="name">The package name.</param>
    /// <param name="caller">The caller.</param>
    /// <param name="service">The service, to resolve the name.</param>
    /// <param name="watcher">The feed watcher.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    internal static Task ImportOnCreationAsync(string ecosystem, string name, Caller caller, NextVersionService service, FeedWatcher watcher, CancellationToken cancellationToken)
    {
        // A new package is created with its default expected feeds and its import job; while that job exists, its feeds are synced first (ADR 0017).
        var (_, key) = service.Resolve(ecosystem, name);
        return watcher.ImportBeforeAllocatingAsync(key, caller.AccountId, caller.Subject, cancellationToken);
    }

    /// <summary>
    /// The commit of a request (ADR 0021, ADR 0022): the body's, which must match the OIDC token's <c>sha</c> when the
    /// token has one (<c>CommitMismatch</c> otherwise); without one, the token's.
    /// </summary>
    /// <param name="caller">The caller.</param>
    /// <param name="fromBody">The body's commit.</param>
    /// <returns>The commit, or <c>null</c>.</returns>
    /// <exception cref="VersioningException">The commits differ, or the body's isn't a commit.</exception>
    internal static string? Commit(Caller caller, string? fromBody)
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

    /// <summary>Parses a lease ID from a body.</summary>
    /// <param name="value">The value, or <c>null</c>.</param>
    /// <returns>The ID, or <c>null</c>.</returns>
    /// <exception cref="VersioningException">The value isn't a lease ID.</exception>
    internal static Guid? LeaseId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return Guid.TryParse(value, out var id) ? id : throw new VersioningException(VersioningError.InvalidRequest, $"'lease' must be a lease ID; '{value}' isn't.");
    }

    /// <summary>The run identity of a request: the token's, or for the development caller the body's.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="fromBody">The body's run identity.</param>
    /// <returns>The run identity, or <c>null</c>.</returns>
    internal static string? RunIdentity(Caller caller, string? fromBody) =>
        caller.RunIdentity ?? (ReferenceEquals(caller, Caller.Development) ? fromBody : null);

    private static async Task<IResult> NextAsync(
        string ecosystem,
        string name,
        NextVersionBody body,
        HttpContext http,
        NextVersionService service,
        FeedWatcher watcher,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        if (!caller.IsAuthenticated)
        {
            return Problems.Unauthorized();
        }

        if (!caller.CanVersion(ecosystem, name, body.IsStable))
        {
            return Problems.Forbidden($"The token doesn't allow {(body.IsStable ? "stable" : "prerelease")} versions of {ecosystem}/{name}.");
        }

        var bump = Bump.None;
        if (!string.IsNullOrEmpty(body.Bump) && (!Enum.TryParse(body.Bump, ignoreCase: true, out bump) || int.TryParse(body.Bump, out _)))
        {
            throw new VersioningException(VersioningError.InvalidRequest, "'bump' must be none, patch, minor or major.");
        }

        if (bump != Bump.None && !caller.CanBump(ecosystem, name))
        {
            return Problems.Forbidden($"The token doesn't allow bumping {ecosystem}/{name}.");
        }

        var request = new NextVersionRequest(
            ecosystem,
            name,
            body.Scheme,
            body.Base,
            bump,
            body.Stage ?? string.Empty,
            body.IsStable,
            body.PrereleaseFormat,
            body.Prefix,
            body.Postfix,
            body.Metadata,
            body.MetadataFormat,
            body.Parameter,
            RunIdentity(caller, body.RunIdentity),
            caller.Subject,
            caller.AccountId,
            Commit(caller, body.Commit),
            LeaseId(body.Lease),
            body.HotfixBase,
            body.HotfixBaseCommit);
        await ImportOnCreationAsync(ecosystem, name, caller, service, watcher, cancellationToken).ConfigureAwait(false);
        var result = await service.NextAsync(request, cancellationToken).ConfigureAwait(false);
        if (result.Allocated && !result.Reused)
        {
            var logger = loggerFactory.CreateLogger(typeof(VersionEndpoints));
            LogAllocated(logger, ecosystem, name, result.FullVersion, result.Line, request.Stage, caller.Subject);
        }

        return TypedResults.Ok(result);
    }

    private static async Task<IResult> RecordAsync(
        string ecosystem,
        string name,
        RecordVersionBody body,
        HttpContext http,
        NextVersionService service,
        FeedWatcher watcher,
        CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        if (!caller.IsAuthenticated)
        {
            return Problems.Unauthorized();
        }

        if (!caller.CanVersion(ecosystem, name, true))
        {
            return Problems.Forbidden($"The token doesn't allow stable versions of {ecosystem}/{name}.");
        }

        var request = new RecordVersionRequest(
            ecosystem,
            name,
            body.Version ?? string.Empty,
            body.Scheme,
            body.Metadata,
            body.Stage,
            RunIdentity(caller, body.RunIdentity),
            caller.Subject,
            caller.AccountId,
            Commit(caller, body.Commit),
            LeaseId(body.Lease));
        await ImportOnCreationAsync(ecosystem, name, caller, service, watcher, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(await service.RecordAsync(request, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<IResult> ImportAsync(
        string ecosystem,
        string name,
        ImportBody body,
        HttpContext http,
        NextVersionService service,
        PackageStore packages,
        FeedFetcher fetcher,
        FeedWatcher watcher,
        CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        if (Problems.RequireAdmin(caller) is { } problem)
        {
            return problem;
        }

        if (body.Source == null || string.IsNullOrEmpty(body.Source.Type))
        {
            throw new ManagementException(ManagementError.InvalidRequest, "'source.type' is required, e.g. nuget-v3, npm, cargo-sparse, git or file.");
        }

        var (resolved, key) = service.Resolve(ecosystem, name);
        var (feed, source) = FeedFetcher.Check(body.Source, key.Ecosystem, key.Name);

        // An import of a new package creates it first, with its default expected feeds and their import job in one
        // transaction, like every way of creating one (ADR 0017): a cancelled or concurrent request can't leave the
        // package without them.
        if (await packages.FindAsync(key, cancellationToken).ConfigureAwait(false) == null)
        {
            try
            {
                await packages.CreateAsync(key, caller.AccountId, null, false, watcher.DefaultFeeds(key.Ecosystem), caller.Subject, cancellationToken).ConfigureAwait(false);
            }
            catch (ManagementException exception) when (exception.Error == ManagementError.PackageExists)
            {
                // Another request created it a moment ago, with its defaults.
            }
        }

        return TypedResults.Ok(await ImportVersionsAsync(key, resolved, body, feed, source, caller, packages, fetcher, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<ImportResult> ImportVersionsAsync(
        PackageKey key,
        IEcosystem resolved,
        ImportBody body,
        IFeedSource? feed,
        ImportSource source,
        Caller caller,
        PackageStore packages,
        FeedFetcher fetcher,
        CancellationToken cancellationToken)
    {
        if (body.Versions != null)
        {
            return await packages.ImportAsync(key, resolved, caller.AccountId, source, body.Versions, caller.Subject, cancellationToken).ConfigureAwait(false);
        }

        if (feed == null)
        {
            throw new ManagementException(ManagementError.InvalidRequest, $"The server can't read git or file sources; send 'versions' (e.g. with vnr import --from {source.Type}).");
        }

        // The server reads the feed through the guard (ADR 0016) and imports what it has in requests of the usual size.
        var fetched = await fetcher.FetchAsync(feed, source, key.Name, cancellationToken).ConfigureAwait(false);

        // Highest first: an import sets a missing line from the highest stable version it has, so that one goes in the first chunk.
        var ordered = FeedSources.HighestFirst(fetched.Versions, x => x.Version);
        ImportResult? total = null;
        for (var start = 0; start == 0 || start < ordered.Count; start += PackageStore.MaxImportSize)
        {
            var chunk = ordered.Skip(start).Take(PackageStore.MaxImportSize).ToList();
            var result = await packages.ImportAsync(key, resolved, caller.AccountId, source, chunk, caller.Subject, cancellationToken).ConfigureAwait(false);
            total = total == null
                ? result
                : new ImportResult(
                    total.Imported + result.Imported,
                    total.AlreadyKnown + result.AlreadyKnown,
                    [.. total.Skipped, .. result.Skipped],
                    result.Line,
                    total.SuggestedScheme == VersioningScheme.FourPartName ? total.SuggestedScheme : result.SuggestedScheme);
        }

        return total! with { Warnings = fetched.Warnings };
    }

    private static async Task<IResult> LatestAsync(
        string ecosystem,
        string name,
        string? line,
        bool? prerelease,
        string? status,
        HttpContext http,
        NextVersionService service,
        PackageStore packages,
        CancellationToken cancellationToken)
    {
        var (package, problem) = await ReadablePackageAsync(ecosystem, name, http, service, packages, cancellationToken).ConfigureAwait(false);
        if (problem != null)
        {
            return problem;
        }

        Line? parsedLine = null;
        if (!string.IsNullOrEmpty(line))
        {
            parsedLine = Line.TryParse(line, out var value) ? value : throw new VersioningException(VersioningError.InvalidRequest, $"'{line}' isn't a line, e.g. 1.2.");
        }

        var latest = await packages.GetLatestAsync(package!.Id, package.Scheme, parsedLine, prerelease ?? false, status == "seen", cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(new LatestResponse(latest));
    }

    private static async Task<IResult> GetVersionAsync(string ecosystem, string name, string version, HttpContext http, NextVersionService service, PackageStore packages, CancellationToken cancellationToken)
    {
        var (package, problem) = await ReadablePackageAsync(ecosystem, name, http, service, packages, cancellationToken).ConfigureAwait(false);
        if (problem != null)
        {
            return problem;
        }

        if (!NuGetVersion.TryParse(version, out var parsed))
        {
            throw new VersioningException(VersioningError.InvalidRequest, $"'{version}' isn't a version.");
        }

        var lookup = await packages.FindVersionAsync(package!.Id, parsed, cancellationToken).ConfigureAwait(false)
            ?? throw new ManagementException(ManagementError.VersionNotFound, $"{package.Ecosystem}/{package.Name} {parsed.ToNormalizedString()} was never allocated or seen on a feed.");
        return TypedResults.Ok(lookup);
    }

    private static async Task<IResult> ListAsync(
        string ecosystem,
        string name,
        string? status,
        string? stage,
        long? before,
        int? limit,
        bool? stable,
        bool? withCommit,
        HttpContext http,
        NextVersionService service,
        PackageStore packages,
        CancellationToken cancellationToken)
    {
        var (package, problem) = await ReadablePackageAsync(ecosystem, name, http, service, packages, cancellationToken).ConfigureAwait(false);
        if (problem != null)
        {
            return problem;
        }

        var size = Math.Clamp(limit ?? 100, 1, 1000);
        if (stable == true || withCommit == true)
        {
            if (before != null || status != null || stage != null)
            {
                throw new VersioningException(VersioningError.InvalidRequest, "'before', 'status' and 'stage' list allocations; leave them out with 'stable' or 'withCommit'.");
            }

            var releases = await packages.ListReleasesAsync(package!.Id, package.Scheme, stable == true, withCommit == true, size, cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(new VersionPage(releases, null, package.HasExpectedFeed));
        }

        var items = await packages.ListVersionsAsync(package!.Id, status, stage, before, size, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(new VersionPage(items, items.Count == size ? items[^1].Id : null, package.HasExpectedFeed));
    }

    private static async Task<IResult> GetLineAsync(string ecosystem, string name, HttpContext http, NextVersionService service, PackageStore packages, CancellationToken cancellationToken)
    {
        var (package, problem) = await ReadablePackageAsync(ecosystem, name, http, service, packages, cancellationToken).ConfigureAwait(false);
        return problem ?? (IResult)TypedResults.Ok(new LineResponse(package!.CurrentLine?.ToString(), package.Scheme?.Name, package.Scheme?.ManualLine ?? true));
    }

    private static async Task<IResult> SetLineAsync(string ecosystem, string name, LineBody body, HttpContext http, NextVersionService service, PackageStore packages, CancellationToken cancellationToken)
    {
        var caller = Caller.Of(http);
        if (Problems.RequireAdmin(caller) is { } problem)
        {
            return problem;
        }

        if (!Line.TryParse(body.Line, out var line))
        {
            throw new VersioningException(VersioningError.InvalidRequest, "'line' must be a line, e.g. 1.2 or 1.2.3.");
        }

        var (_, key) = service.Resolve(ecosystem, name);
        var package = await packages.SetLineAsync(key, line, caller.Subject, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(new LineResponse(package.CurrentLine?.ToString(), package.Scheme?.Name, package.Scheme?.ManualLine ?? true));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Allocated {Ecosystem}/{Name} {Version} in line {Line} for stage {Stage} ({Actor})")]
    private static partial void LogAllocated(ILogger logger, string ecosystem, string name, string version, string line, string stage, string actor);
}
