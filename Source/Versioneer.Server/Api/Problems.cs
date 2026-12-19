// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Problems.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Api;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Versioneer.Domain.Management;
using Versioneer.Domain.Versioning;
using Versioneer.Server.Auth;

/// <summary>RFC 9457 problems with a <c>code</c> extension, which clients branch on (plan §9).</summary>
internal static class Problems
{
    /// <summary>Creates a problem.</summary>
    /// <param name="status">The HTTP status.</param>
    /// <param name="code">The code.</param>
    /// <param name="detail">The detail.</param>
    /// <returns>The result.</returns>
    public static ProblemHttpResult Create(int status, string code, string detail) =>
        TypedResults.Problem(detail, statusCode: status, title: code, extensions: new Dictionary<string, object?> { ["code"] = code });

    /// <summary>Maps a versioning error; <c>LeaseHeld</c> adds <c>Retry-After</c> (ADR 0022).</summary>
    /// <param name="exception">The exception.</param>
    /// <returns>The result.</returns>
    public static IResult From(VersioningException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var status = exception.Error switch
        {
            VersioningError.UnknownEcosystem or VersioningError.LeaseNotFound => StatusCodes.Status404NotFound,
            VersioningError.InvalidVersion or VersioningError.VersionNotInScheme => StatusCodes.Status422UnprocessableEntity,
            VersioningError.RateLimited => StatusCodes.Status429TooManyRequests,
            VersioningError.LeaseRequiresWorkload or VersioningError.LeaseOwnedByAnotherRun => StatusCodes.Status403Forbidden,
            VersioningError.LeaseEnded => StatusCodes.Status410Gone,
            VersioningError.SchemeMismatch or VersioningError.OperationNotSupportedForScheme or VersioningError.VersionExists
                or VersioningError.LeaseHeld or VersioningError.LeaseLost or VersioningError.LeaseNotHeld or VersioningError.LeaseBaseConflict
                or VersioningError.OutOfOrder or VersioningError.HotfixNotAllowed or VersioningError.HotfixRoomTaken
                or VersioningError.HotfixRoomFull => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status400BadRequest,
        };
        var problem = Create(status, exception.Error.ToString(), exception.Message);
        return exception.RetryAfter is { } retryAfter ? new RetryAfterResult(problem, retryAfter) : problem;
    }

    /// <summary>Maps a management error.</summary>
    /// <param name="exception">The exception.</param>
    /// <returns>The result.</returns>
    public static ProblemHttpResult From(ManagementException exception) => Create(
        exception.Error switch
        {
            ManagementError.AccountNotFound or ManagementError.ClaimNotFound or ManagementError.DeployKeyNotFound or ManagementError.PackageNotFound
                or ManagementError.TrustPolicyNotFound or ManagementError.FeedPackageNotFound or ManagementError.VersionNotFound
                or ManagementError.FeedCredentialNotFound => StatusCodes.Status404NotFound,
            ManagementError.AccountExists or ManagementError.ClaimConflict or ManagementError.ProtectedName or ManagementError.DeployKeyExists
                or ManagementError.PackageExists or ManagementError.SchemeChangeRejected or ManagementError.TrustPolicyExists => StatusCodes.Status409Conflict,
            ManagementError.FeedUnavailable => StatusCodes.Status502BadGateway,
            _ => StatusCodes.Status400BadRequest,
        },
        exception.Error.ToString(),
        exception.Message);

    /// <summary>The caller has no valid token.</summary>
    /// <returns>The result.</returns>
    public static ProblemHttpResult Unauthorized() =>
        Create(StatusCodes.Status401Unauthorized, "Unauthorized", "Send an access token from /v1/auth/token as 'Authorization: Bearer <token>'.");

    /// <summary>The caller's token doesn't allow the request.</summary>
    /// <param name="detail">Why.</param>
    /// <returns>The result.</returns>
    public static ProblemHttpResult Forbidden(string detail) => Create(StatusCodes.Status403Forbidden, "Forbidden", detail);

    /// <summary>Requires the bootstrap admin, which stands in for maintainers until sign-in arrives (Phase 7).</summary>
    /// <param name="caller">The caller.</param>
    /// <returns>A problem, or <c>null</c> if allowed.</returns>
    public static ProblemHttpResult? RequireAdmin(Caller caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (!caller.IsAuthenticated)
        {
            return Unauthorized();
        }

        return caller.IsAdmin ? null : Forbidden("This needs the admin key until maintainers can sign in (Phase 7).");
    }
}

/// <summary>A result with a <c>Retry-After</c> header in whole seconds.</summary>
/// <param name="inner">The result.</param>
/// <param name="retryAfter">How long the client should wait.</param>
internal sealed class RetryAfterResult(IResult inner, TimeSpan retryAfter) : IResult
{
    /// <inheritdoc/>
    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        httpContext.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return inner.ExecuteAsync(httpContext);
    }
}

/// <summary>Turns <see cref="VersioningException"/> and <see cref="ManagementException"/> into problems.</summary>
internal sealed class ProblemFilter : IEndpointFilter
{
    /// <inheritdoc/>
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context).ConfigureAwait(false);
        }
        catch (VersioningException exception)
        {
            return Problems.From(exception);
        }
        catch (ManagementException exception)
        {
            return Problems.From(exception);
        }
    }
}
