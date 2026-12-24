// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ApiModels.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Api;

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

/// <summary>Marker for the request and response types of the v1 API (plan §9).</summary>
internal static class ApiModels
{
}

/// <summary>The body of <c>POST …/leases</c> (ADR 0022).</summary>
/// <param name="Stage">The stage of the build.</param>
/// <param name="Commit">The commit the build is built from; it must match the OIDC token's <c>sha</c> when that has one.</param>
/// <param name="RunId">The CI run's ID, as the client knows it; informational: the token's run identifies the holder.</param>
/// <param name="RunAttempt">The run's attempt, e.g. <c>GITHUB_RUN_ATTEMPT</c>.</param>
/// <param name="HoldSeconds">How long the client wants to hold the lease once acquired (default 900), capped by <c>Versioneer:Leases:MaxHoldSeconds</c>.</param>
internal sealed record LeaseBody(string? Stage, string? Commit, string? RunId, string? RunAttempt, int? HoldSeconds);

/// <summary>A lease (ADR 0022).</summary>
/// <param name="Id">The lease's ID.</param>
/// <param name="State"><c>waiting</c>, <c>held</c> or <c>ended</c>.</param>
/// <param name="Position">0 when held or ended; otherwise how many live leases are ahead in the waiting line.</param>
/// <param name="Fence">The fencing number: per package, increasing.</param>
/// <param name="ExpiresAt">When the lease lapses without a renewal (held) or a poll (waiting).</param>
/// <param name="HoldUntil">When a held lease ends whatever the renewals, or <c>null</c> while waiting.</param>
/// <param name="EndReason"><c>released</c>, <c>expired</c>, <c>abandoned</c> or <c>dropped</c>, once ended.</param>
internal sealed record LeaseResponse(
    Guid Id,
    string State,
    int Position,
    long Fence,
    DateTime ExpiresAt,
    DateTime? HoldUntil,
    string? EndReason);

/// <summary>The body of <c>POST /v1/accounts</c>.</summary>
/// <param name="Name">The name.</param>
/// <param name="Kind"><c>user</c> or <c>organization</c>.</param>
internal sealed record CreateAccountBody(string? Name, string? Kind);

/// <summary>An account.</summary>
/// <param name="Name">The name.</param>
/// <param name="Kind">The kind.</param>
/// <param name="CreatedAt">When it was created.</param>
internal sealed record AccountResponse(string Name, string Kind, DateTime CreatedAt);

/// <summary>The body of <c>POST …/claims</c>.</summary>
/// <param name="Pattern">The pattern, e.g. <c>nuget/Sundew*</c>.</param>
/// <param name="AllowProtected">Admin override for a protected name (plan §6.3).</param>
internal sealed record CreateClaimBody(string? Pattern, bool? AllowProtected);

/// <summary>A claim.</summary>
/// <param name="Id">The ID.</param>
/// <param name="Pattern">The pattern.</param>
/// <param name="ProtectedOverride">Whether it overlaps a protected name by admin override.</param>
/// <param name="CreatedAt">When it was created.</param>
internal sealed record ClaimResponse(long Id, string Pattern, bool ProtectedOverride, DateTime CreatedAt);

/// <summary>The token endpoint's answer (RFC 6749 §5.1).</summary>
/// <param name="AccessToken">The access token.</param>
/// <param name="TokenType">Always <c>Bearer</c>.</param>
/// <param name="ExpiresIn">Seconds until it expires.</param>
/// <param name="Scope">What it allows.</param>
/// <param name="IssuedTokenType">For a token exchange (RFC 8693): <c>urn:ietf:params:oauth:token-type:access_token</c>.</param>
internal sealed record TokenResponse(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("token_type")] string TokenType,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("scope")] string Scope,
    [property: JsonPropertyName("issued_token_type"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? IssuedTokenType = null);

/// <summary>The token endpoint's error (RFC 6749 §5.2).</summary>
/// <param name="Error">The error code, e.g. <c>invalid_client</c>.</param>
/// <param name="ErrorDescription">A description.</param>
internal sealed record TokenError(
    [property: JsonPropertyName("error")] string Error,
    [property: JsonPropertyName("error_description")] string ErrorDescription);

/// <summary>An OIDC issuer the server trusts (plan §7.1).</summary>
/// <param name="Name">The name trust policies refer to.</param>
/// <param name="Issuer">The tokens' <c>iss</c>.</param>
/// <param name="Kind"><c>github</c>, <c>gitlab</c>, <c>entra</c> or <c>generic</c>.</param>
/// <param name="Audience">The audience to request tokens for.</param>
internal sealed record OidcIssuerResponse(string Name, string Issuer, string Kind, string Audience);

/// <summary>The body of <c>PUT …/trust-policies</c>: the policies of one pattern, replacing the ones it has.</summary>
/// <param name="Package">The pattern, e.g. <c>nuget/Sundew*</c>. Claimed for the account.</param>
/// <param name="Policies">The policies.</param>
/// <param name="AllowProtected">Admin override for protected names.</param>
internal sealed record ApplyTrustBody(string? Package, IReadOnlyList<TrustPolicyBody>? Policies, bool? AllowProtected);

/// <summary>A trust policy to create or update.</summary>
/// <param name="Name">The name, unique in the account.</param>
/// <param name="Issuer">The issuer's name, e.g. <c>github</c>.</param>
/// <param name="Match">What it matches.</param>
/// <param name="Allow"><c>stable</c>, <c>prerelease</c> and/or <c>bump</c>.</param>
internal sealed record TrustPolicyBody(string? Name, string? Issuer, TrustMatchBody? Match, IReadOnlyList<string>? Allow);

/// <summary>What a trust policy matches.</summary>
/// <param name="Repository">The repository, e.g. <c>sundews/Sundew.Packaging</c> or <c>sundews/*</c>.</param>
/// <param name="RepositoryId">The repository's ID to pin, or <c>null</c> to pin it on first use.</param>
/// <param name="OwnerId">The owner's ID to pin, or <c>null</c> to pin it on first use.</param>
/// <param name="Workflows">Workflow files, or <c>null</c> for any.</param>
/// <param name="Refs">Refs, e.g. <c>refs/heads/release/*</c>, or <c>null</c> for any.</param>
/// <param name="Environments">Environments, or <c>null</c> for any.</param>
internal sealed record TrustMatchBody(
    string? Repository,
    string? RepositoryId,
    string? OwnerId,
    IReadOnlyList<string>? Workflows,
    IReadOnlyList<string>? Refs,
    IReadOnlyList<string>? Environments);

/// <summary>A trust policy.</summary>
/// <param name="Name">The name.</param>
/// <param name="Package">The pattern it covers.</param>
/// <param name="Issuer">The issuer's name.</param>
/// <param name="Match">What it matches; the IDs are the pinned ones.</param>
/// <param name="Allow"><c>stable</c>, <c>prerelease</c> and/or <c>bump</c>.</param>
/// <param name="Pins">The IDs pinned for the policy's owner and repositories.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="UpdatedAt">When it was last changed.</param>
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
/// <param name="Kind"><c>owner</c> or <c>repository</c>.</param>
/// <param name="Path">The path, lower case.</param>
/// <param name="Id">The ID.</param>
/// <param name="PinnedAt">When it was pinned.</param>
internal sealed record TrustPinResponse(string Kind, string Path, string Id, DateTime PinnedAt);
