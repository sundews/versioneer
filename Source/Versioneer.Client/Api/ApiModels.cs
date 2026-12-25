// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ApiModels.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Api;

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

/// <summary>
/// Marker for the v1 API types as vnr sees them (plan §9). They mirror the server's request and response types; the
/// server tests run vnr's commands against a real server, so the two can't drift apart unnoticed.
/// </summary>
internal static class ApiModels
{
}

/// <summary>The body of <c>POST …/leases</c> (ADR 0022).</summary>
/// <param name="Stage">The stage of the build.</param>
/// <param name="Commit">The commit the build is built from.</param>
/// <param name="RunId">The CI run's ID.</param>
/// <param name="RunAttempt">The run's attempt.</param>
/// <param name="HoldSeconds">How long to hold the lease once acquired; the server caps it.</param>
internal sealed record LeaseBody(string? Stage, string? Commit, string? RunId, string? RunAttempt, int? HoldSeconds);

/// <summary>A lease (ADR 0022).</summary>
/// <param name="Id">The lease's ID.</param>
/// <param name="State"><c>waiting</c>, <c>held</c> or <c>ended</c>.</param>
/// <param name="Position">How many live leases are ahead in the waiting line; 0 when held or ended.</param>
/// <param name="Fence">The fencing number.</param>
/// <param name="ExpiresAt">When the lease lapses without a renewal or poll.</param>
/// <param name="HoldUntil">When a held lease ends whatever the renewals.</param>
/// <param name="EndReason">Why it ended, or <c>null</c>.</param>
internal sealed record LeaseResponse(
    Guid Id,
    string State,
    int Position,
    long Fence,
    DateTime ExpiresAt,
    DateTime? HoldUntil,
    string? EndReason)
{
    /// <summary>Gets a value indicating whether the lease is held.</summary>
    public bool IsHeld => this.State == "held";

    /// <summary>Gets a value indicating whether the lease has ended.</summary>
    public bool IsEnded => this.State == "ended";
}

/// <summary>The token endpoint's answer (RFC 6749 §5.1).</summary>
internal sealed record TokenResponse(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("token_type")] string TokenType,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("scope")] string Scope);

/// <summary>The token endpoint's error (RFC 6749 §5.2).</summary>
internal sealed record TokenError(
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("error_description")] string? ErrorDescription);

/// <summary>The body of <c>POST /v1/accounts</c>.</summary>
internal sealed record CreateAccountBody(string Name, string Kind);

/// <summary>An account.</summary>
internal sealed record AccountResponse(string Name, string Kind, DateTime CreatedAt);

/// <summary>An OIDC issuer the server trusts.</summary>
internal sealed record OidcIssuerResponse(string Name, string Issuer, string Kind, string Audience);

/// <summary>The body of <c>PUT …/trust-policies</c>.</summary>
internal sealed record ApplyTrustBody(string Package, IReadOnlyList<TrustPolicyBody> Policies, bool? AllowProtected);

/// <summary>A trust policy to create or update.</summary>
internal sealed record TrustPolicyBody(string Name, string Issuer, TrustMatchBody Match, IReadOnlyList<string> Allow);

/// <summary>What a trust policy matches.</summary>
internal sealed record TrustMatchBody(
    string Repository,
    string? RepositoryId,
    string? OwnerId,
    IReadOnlyList<string>? Workflows,
    IReadOnlyList<string>? Refs,
    IReadOnlyList<string>? Environments);

/// <summary>A trust policy.</summary>
internal sealed record TrustPolicyResponse(
    string Name,
    string Package,
    string Issuer,
    TrustMatchBody Match,
    IReadOnlyList<string> Allow,
    IReadOnlyList<TrustPinResponse> Pins,
    DateTime CreatedAt,
    DateTime UpdatedAt);

/// <summary>A pinned ID.</summary>
internal sealed record TrustPinResponse(string Kind, string Path, string Id, DateTime PinnedAt);

/// <summary>An RFC 9457 problem with the server's <c>code</c> extension.</summary>
/// <param name="Title">The title.</param>
/// <param name="Status">The HTTP status.</param>
/// <param name="Detail">The detail.</param>
/// <param name="Code">The code, e.g. <c>LeaseEnded</c>.</param>
internal sealed record Problem(string? Title, int? Status, string? Detail, string? Code);

/// <summary>
/// The parts of an sva result file (<c>sva --output</c>) that <c>vnr conclude --analysis</c> reads (ADR 0024): the
/// top-level bump, whether it is within sva's <c>--max-bump</c>, the commit it compared with and the packages whose
/// public API it couldn't compare; other properties are ignored.
/// </summary>
/// <param name="Bump">The bump in lower case (<c>none</c>, <c>patch</c>, <c>minor</c> or <c>major</c>), or <c>null</c> for none.</param>
/// <param name="BumpAllowed">Whether the bump is within sva's <c>--max-bump</c>; <c>null</c> when sva had none.</param>
/// <param name="Base">What the sources were compared with, or <c>null</c> when sva only compared packages.</param>
/// <param name="Packages">The compared packages.</param>
internal sealed record AnalysisResult(string? Bump, bool? BumpAllowed, AnalysisBase? Base = null, IReadOnlyList<AnalysisPackage>? Packages = null);

/// <summary>The base of an sva result.</summary>
/// <param name="Commit">The full name of its commit.</param>
internal sealed record AnalysisBase(string? Commit);

/// <summary>A package of an sva result.</summary>
/// <param name="Id">The package's ID.</param>
/// <param name="ApiCompared">Whether its public API was compared.</param>
/// <param name="ApiNote">Why its public API couldn't be compared, or <c>null</c>.</param>
/// <param name="ChangedDeclarations">The changed declarations sva took to leave the public API as it is, because it wasn't compared.</param>
internal sealed record AnalysisPackage(string? Id, bool? ApiCompared, string? ApiNote, IReadOnlyList<string>? ChangedDeclarations);

/// <summary>Source-generated JSON for the API types (no reflection, for Native AOT).</summary>
[JsonSourceGenerationOptions(System.Text.Json.JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LeaseBody))]
[JsonSerializable(typeof(LeaseResponse))]
[JsonSerializable(typeof(CreateAccountBody))]
[JsonSerializable(typeof(AccountResponse))]
[JsonSerializable(typeof(IReadOnlyList<AccountResponse>))]
[JsonSerializable(typeof(IReadOnlyList<OidcIssuerResponse>))]
[JsonSerializable(typeof(ApplyTrustBody))]
[JsonSerializable(typeof(IReadOnlyList<TrustPolicyResponse>))]
[JsonSerializable(typeof(TokenResponse))]
[JsonSerializable(typeof(TokenError))]
[JsonSerializable(typeof(Problem))]
[JsonSerializable(typeof(AnalysisResult))]
internal sealed partial class ClientJsonContext : JsonSerializerContext
{
}
