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
using Versioneer.Infrastructure.Packages;

/// <summary>Marker for the request and response types of the v1 API (plan §9).</summary>
internal static class ApiModels
{
}

/// <summary>The body of <c>versions:next</c>.</summary>
/// <param name="Scheme">The scheme: required while the package has none, otherwise a check (ADR 0010).</param>
/// <param name="Base">The base version, or <c>null</c> to use the current line.</param>
/// <param name="Bump"><c>none</c> (default), <c>patch</c>, <c>minor</c> or <c>major</c>.</param>
/// <param name="Stage">The stage name.</param>
/// <param name="IsStable">Whether this is a stable build.</param>
/// <param name="PrereleaseFormat">The prerelease format.</param>
/// <param name="Prefix">The prerelease prefix.</param>
/// <param name="Postfix">The prerelease postfix.</param>
/// <param name="Metadata">The build metadata.</param>
/// <param name="MetadataFormat">The metadata format.</param>
/// <param name="Parameter">The value of <c>{Parameter}</c>.</param>
/// <param name="RunIdentity">Development only (anonymous access): the CI run. Otherwise it comes from the token.</param>
/// <param name="Commit">
/// The commit the version is built from (ADR 0021): 40 or 64 hex digits. When the OIDC token has a <c>sha</c> and this
/// differs, the request fails with <c>CommitMismatch</c> (400, ADR 0022); without it the token's is used. Stored with a
/// stable allocation; a prerelease stores nothing.
/// </param>
/// <param name="Lease">
/// The ID of the package's lease the caller holds (ADR 0022). A stable request then bumps from the release base stored
/// on the lease and ends it; <c>LeaseLost</c> (409) when it isn't the caller's live held lease. Without it, a stable
/// request fails with <c>LeaseHeld</c> (409, <c>Retry-After</c>) while another run holds the lease.
/// </param>
/// <param name="HotfixBase">
/// For a prerelease without a lease (ADR 0023): the release base the client found the build to be a hotfix of; the
/// prerelease then previews its next patch. <c>HotfixNotAllowed</c> (409) for a step of 1, a scheme other than
/// <c>three-part</c> or a base that isn't a known stable version, <c>HotfixRoomFull</c> and <c>HotfixRoomTaken</c> (409)
/// as for a stable hotfix; a minor or major bump, or a base in a newer line, makes it an ordinary preview. A stable
/// request with it is <c>InvalidRequest</c> (400).
/// </param>
/// <param name="HotfixBaseCommit">The commit of <paramref name="HotfixBase"/>, when the client knows it.</param>
internal sealed record NextVersionBody(
    string? Scheme,
    string? Base,
    string? Bump,
    string? Stage,
    bool IsStable,
    string? PrereleaseFormat,
    string? Prefix,
    string? Postfix,
    string? Metadata,
    string? MetadataFormat,
    string? Parameter,
    string? RunIdentity,
    string? Commit,
    string? Lease,
    string? HotfixBase = null,
    string? HotfixBaseCommit = null);

/// <summary>The body of <c>versions:record</c>.</summary>
/// <param name="Version">The stable version the client chose.</param>
/// <param name="Scheme">The scheme: required while the package has none, otherwise a check.</param>
/// <param name="Metadata">Build metadata to add.</param>
/// <param name="Stage">The stage name.</param>
/// <param name="RunIdentity">Development only: the CI run.</param>
/// <param name="Commit">The commit the version is built from (ADR 0021); it must match the OIDC token's <c>sha</c> when that has one.</param>
/// <param name="Lease">The ID of the package's lease the caller holds (ADR 0022); recording with it ends it.</param>
internal sealed record RecordVersionBody(string? Version, string? Scheme, string? Metadata, string? Stage, string? RunIdentity, string? Commit, string? Lease);

/// <summary>The body of <c>POST …/leases</c> (ADR 0022).</summary>
/// <param name="Stage">The stage of the build.</param>
/// <param name="Commit">The commit the build is built from; it must match the OIDC token's <c>sha</c> when that has one.</param>
/// <param name="RunId">The CI run's ID, as the client knows it; informational: the token's run identifies the holder.</param>
/// <param name="RunAttempt">The run's attempt, e.g. <c>GITHUB_RUN_ATTEMPT</c>.</param>
/// <param name="HoldSeconds">How long the client wants to hold the lease once acquired (default 900), capped by <c>Versioneer:Leases:MaxHoldSeconds</c>.</param>
internal sealed record LeaseBody(string? Stage, string? Commit, string? RunId, string? RunAttempt, int? HoldSeconds);

/// <summary>The body of <c>PUT …/leases/{id}/base</c> (ADR 0022).</summary>
/// <param name="BaseVersion">The release base: the highest stable version on the build's history, or <c>null</c> before the first release.</param>
/// <param name="BaseCommit">The release base's commit, or <c>null</c>.</param>
/// <param name="Hotfix">
/// Whether the build is a hotfix of the release base (ADR 0023); refused without a base and when the package's patch
/// step is 1. <c>null</c> is <c>false</c>.
/// </param>
internal sealed record LeaseBaseBody(string? BaseVersion, string? BaseCommit, bool? Hotfix = null);

/// <summary>A lease (ADR 0022).</summary>
/// <param name="Id">The lease's ID.</param>
/// <param name="State"><c>waiting</c>, <c>held</c> or <c>ended</c>.</param>
/// <param name="Position">0 when held or ended; otherwise how many live leases are ahead in the waiting line.</param>
/// <param name="Fence">The fencing number: per package, increasing.</param>
/// <param name="ExpiresAt">When the lease lapses without a renewal (held) or a poll (waiting).</param>
/// <param name="HoldUntil">When a held lease ends whatever the renewals, or <c>null</c> while waiting.</param>
/// <param name="EndReason"><c>released</c>, <c>allocated</c>, <c>expired</c>, <c>abandoned</c> or <c>dropped</c>, once ended.</param>
/// <param name="BaseSet">Whether the release base is stored.</param>
/// <param name="BaseVersion">The release base, or <c>null</c>.</param>
/// <param name="BaseCommit">The release base's commit, or <c>null</c>.</param>
/// <param name="AllocationId">The allocation made with the lease, or <c>null</c>.</param>
/// <param name="Hotfix">Whether the build is a hotfix of the release base (ADR 0023).</param>
/// <param name="PatchStep">The package's patch step as it counts (ADR 0023): 1 unless a <c>three-part</c> package has 10 or 100.</param>
internal sealed record LeaseResponse(
    Guid Id,
    string State,
    int Position,
    long Fence,
    DateTime ExpiresAt,
    DateTime? HoldUntil,
    string? EndReason,
    bool BaseSet,
    string? BaseVersion,
    string? BaseCommit,
    long? AllocationId,
    bool Hotfix,
    int PatchStep);

/// <summary>The body of <c>versions:import</c>.</summary>
/// <param name="Source">
/// Where the versions come from. The type must fit the package's ecosystem; a feed's URL is absolute http(s), the
/// public registry's when omitted, and its name defaults to the package's.
/// </param>
/// <param name="Versions">
/// The versions, at most 5000; a version without a state keeps the state it has. Omitted (<c>null</c>), the server
/// reads the feed itself through its fetch guard (ADR 0016): not for <c>git</c> and <c>file</c>.
/// </param>
internal sealed record ImportBody(ImportSource? Source, IReadOnlyList<ImportedVersion>? Versions);

/// <summary>The body of <c>PUT …/feeds</c>: the package's expected feeds, replacing the ones it has (ADR 0017).</summary>
/// <param name="Feeds">The feeds; an empty list removes them all.</param>
internal sealed record FeedsBody(IReadOnlyList<FeedBody?>? Feeds);

/// <summary>An expected feed to set.</summary>
/// <param name="Type">The source type: <c>nuget-v3</c>, <c>npm</c> or <c>cargo-sparse</c>, fitting the package's ecosystem.</param>
/// <param name="Url">The feed's URL, absolute http(s); the public registry's when omitted.</param>
/// <param name="Name">The package's name in the feed, when it isn't the package's own.</param>
/// <param name="Stages">The stages whose versions are expected there; omitted, every stage.</param>
internal sealed record FeedBody(string? Type, string? Url, string? Name, IReadOnlyList<string>? Stages);

/// <summary>The latest version, or <c>null</c>.</summary>
/// <param name="Version">The full version.</param>
internal sealed record LatestResponse(string? Version);

/// <summary>A page of versions.</summary>
/// <param name="Items">
/// The versions, newest first: allocations by allocation, or, with <c>stable</c> or <c>withCommit</c>, the package's
/// releases by version, imported and observed versions included (ADR 0021).
/// </param>
/// <param name="Next">The cursor for the next page (<c>?before=</c>), or <c>null</c>; always <c>null</c> for the releases.</param>
/// <param name="HasExpectedFeeds">Whether the package has expected feeds, so only <c>seen</c> versions are known to be published.</param>
internal sealed record VersionPage(IReadOnlyList<VersionEntry> Items, long? Next, bool HasExpectedFeeds);

/// <summary>The package's line.</summary>
/// <param name="Line">The current line, or <c>null</c>.</param>
/// <param name="Scheme">The scheme, or <c>null</c>.</param>
/// <param name="ManualLine">Whether the line can be set by hand.</param>
internal sealed record LineResponse(string? Line, string? Scheme, bool ManualLine);

/// <summary>The body of <c>PUT …/line</c>.</summary>
/// <param name="Line">The line, e.g. <c>1.2</c> or <c>1.2.3</c>.</param>
internal sealed record LineBody(string? Line);

/// <summary>The body of <c>POST /v1/packages/{eco}/{name}</c>.</summary>
/// <param name="Scheme">The scheme, or <c>null</c> for the claim's default.</param>
/// <param name="IsPrivate">Whether reading its versions needs a token.</param>
/// <param name="Account">The account it belongs to.</param>
internal sealed record CreatePackageBody(string? Scheme, bool? IsPrivate, string? Account);

/// <summary>The body of <c>PATCH /v1/packages/{eco}/{name}</c>.</summary>
/// <param name="Scheme">A new scheme.</param>
/// <param name="Line">The line to continue in after a scheme change, or a new current line.</param>
/// <param name="IsPrivate">Whether reading its versions needs a token.</param>
/// <param name="StableAllocationsPerHour">The per-line rate limit.</param>
/// <param name="PatchStep">The step of the ordinary patches (ADR 0023): 1, 10 or 100; more than 1 only in <c>three-part</c>.</param>
internal sealed record PatchPackageBody(string? Scheme, string? Line, bool? IsPrivate, int? StableAllocationsPerHour, int? PatchStep = null);

/// <summary>A package (plan §9).</summary>
/// <param name="Ecosystem">The ecosystem.</param>
/// <param name="Name">The name.</param>
/// <param name="Scheme">The scheme, or <c>null</c>.</param>
/// <param name="Bumps">The bumps the scheme has.</param>
/// <param name="ManualLine">Whether the line comes from the client rather than the date.</param>
/// <param name="CurrentLine">The current line.</param>
/// <param name="IsPrivate">Whether reading its versions needs a token.</param>
/// <param name="Account">The account.</param>
/// <param name="StableAllocationsPerHour">The per-line rate limit.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="PatchStep">The step of the ordinary patches (ADR 0023): 1, 10 or 100.</param>
internal sealed record PackageResponse(
    string Ecosystem,
    string Name,
    string? Scheme,
    IReadOnlyList<string> Bumps,
    bool ManualLine,
    string? CurrentLine,
    bool IsPrivate,
    string? Account,
    int StableAllocationsPerHour,
    DateTime CreatedAt,
    int PatchStep);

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
/// <param name="DefaultScheme">The scheme new packages under it get.</param>
/// <param name="AllowProtected">Admin override for a protected name (plan §6.3).</param>
internal sealed record CreateClaimBody(string? Pattern, string? DefaultScheme, bool? AllowProtected);

/// <summary>The body of <c>PATCH …/claims/{id}</c>.</summary>
/// <param name="DefaultScheme">The default scheme, or <c>null</c> to clear it.</param>
internal sealed record PatchClaimBody(string? DefaultScheme);

/// <summary>A claim.</summary>
/// <param name="Id">The ID.</param>
/// <param name="Pattern">The pattern.</param>
/// <param name="DefaultScheme">The default scheme.</param>
/// <param name="ProtectedOverride">Whether it overlaps a protected name by admin override.</param>
/// <param name="CreatedAt">When it was created.</param>
internal sealed record ClaimResponse(long Id, string Pattern, string? DefaultScheme, bool ProtectedOverride, DateTime CreatedAt);

/// <summary>The body of <c>POST …/deploy-keys</c> (plan §7.2).</summary>
/// <param name="Name">The key's name.</param>
/// <param name="PublicKey">The P-256 public key: PEM, OpenSSH or base64 SubjectPublicKeyInfo.</param>
/// <param name="Patterns">The patterns, e.g. <c>nuget/Sundew*</c>. Each is claimed for the account.</param>
/// <param name="Allow"><c>stable</c> and/or <c>prerelease</c>.</param>
/// <param name="ExpiresAt">When the key expires: mandatory, at most two years ahead.</param>
/// <param name="AllowedNetworks">CIDR ranges assertions may come from.</param>
/// <param name="AllowProtected">Admin override for protected names.</param>
internal sealed record CreateDeployKeyBody(
    string? Name,
    string? PublicKey,
    IReadOnlyList<string>? Patterns,
    IReadOnlyList<string>? Allow,
    DateTime? ExpiresAt,
    IReadOnlyList<string>? AllowedNetworks,
    bool? AllowProtected);

/// <summary>A deploy key. The private key is never sent to the server.</summary>
/// <param name="Id">The key ID: the assertion's <c>kid</c>, <c>iss</c> and <c>sub</c>.</param>
/// <param name="Name">The name.</param>
/// <param name="Patterns">The patterns.</param>
/// <param name="Allow"><c>stable</c> and/or <c>prerelease</c>.</param>
/// <param name="AllowedNetworks">CIDR ranges, or <c>null</c>.</param>
/// <param name="ExpiresAt">When it expires.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="RevokedAt">When it was revoked.</param>
/// <param name="LastUsedAt">When a token was last issued for it.</param>
internal sealed record DeployKeyResponse(
    string Id,
    string Name,
    IReadOnlyList<string> Patterns,
    IReadOnlyList<string> Allow,
    IReadOnlyList<string>? AllowedNetworks,
    DateTime ExpiresAt,
    DateTime CreatedAt,
    DateTime? RevokedAt,
    DateTime? LastUsedAt);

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

/// <summary>The body of <c>PUT /v1/feed-credentials</c> (ADR 0018): the credential for a URL prefix, replacing the one it has.</summary>
/// <param name="Prefix">The URL prefix: absolute http(s), without user info, query or fragment; a path ending in <c>/</c>.</param>
/// <param name="Scheme"><c>basic</c>, <c>bearer</c> or <c>token</c>.</param>
/// <param name="Username">The user name, for <c>basic</c> only, where it is required.</param>
/// <param name="Secret">The password or token. Stored encrypted; never returned.</param>
internal sealed record FeedCredentialBody(string? Prefix, string? Scheme, string? Username, string? Secret)
{
    /// <inheritdoc/>
    public override string ToString() => $"{this.Prefix} ({this.Scheme})";
}

/// <summary>A feed credential, without its secret.</summary>
/// <param name="Id">The ID.</param>
/// <param name="Prefix">The canonical URL prefix it covers.</param>
/// <param name="Scheme"><c>basic</c>, <c>bearer</c> or <c>token</c>.</param>
/// <param name="Username">The user name, for <c>basic</c>.</param>
/// <param name="CreatedAt">When it was added.</param>
/// <param name="UpdatedAt">When it was last replaced.</param>
/// <param name="LastUsedAt">When it was last sent, as recorded at most once a minute, or <c>null</c>.</param>
internal sealed record FeedCredentialResponse(long Id, string Prefix, string Scheme, string? Username, DateTime CreatedAt, DateTime UpdatedAt, DateTime? LastUsedAt);
