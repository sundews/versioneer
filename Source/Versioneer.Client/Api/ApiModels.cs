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

/// <summary>The body of <c>versions:next</c>.</summary>
/// <param name="Scheme">The scheme: required while the package has none, otherwise a check.</param>
/// <param name="Base">The base version of a maintenance line, or <c>null</c> for the current line.</param>
/// <param name="Bump"><c>none</c>, <c>patch</c>, <c>minor</c> or <c>major</c>.</param>
/// <param name="Stage">The stage name.</param>
/// <param name="IsStable">Whether this is a stable build.</param>
/// <param name="PrereleaseFormat">The prerelease format.</param>
/// <param name="Prefix">The prerelease prefix.</param>
/// <param name="Postfix">The prerelease postfix.</param>
/// <param name="Metadata">The build metadata.</param>
/// <param name="MetadataFormat">The metadata format.</param>
/// <param name="Parameter">The value of <c>{Parameter}</c>.</param>
/// <param name="RunIdentity">The CI run, for anonymous development access only.</param>
/// <param name="Commit">The commit the version is built from, 40 or 64 hex digits (ADR 0021); it must match the OIDC token's <c>sha</c> (ADR 0022).</param>
/// <param name="Lease">The ID of the package's lease the run holds (ADR 0022), or <c>null</c>.</param>
/// <param name="HotfixBase">For a prerelease: the release base the build is a hotfix of (ADR 0023), or <c>null</c>.</param>
/// <param name="HotfixBaseCommit">The commit of <paramref name="HotfixBase"/>, or <c>null</c>.</param>
internal sealed record NextVersionBody(
    string? Scheme,
    string? Base,
    string? Bump,
    string Stage,
    bool IsStable,
    string? PrereleaseFormat,
    string? Prefix,
    string? Postfix,
    string? Metadata,
    string? MetadataFormat,
    string? Parameter,
    string? RunIdentity,
    string? Commit = null,
    string? Lease = null,
    string? HotfixBase = null,
    string? HotfixBaseCommit = null);

/// <summary>The body of <c>versions:record</c>.</summary>
/// <param name="Version">The stable version the client chose.</param>
/// <param name="Scheme">The scheme: required while the package has none, otherwise a check.</param>
/// <param name="Metadata">Build metadata to add.</param>
/// <param name="Stage">The stage name.</param>
/// <param name="RunIdentity">The CI run, for anonymous development access only.</param>
/// <param name="Commit">The commit the version is built from (ADR 0021); it must match the OIDC token's <c>sha</c> (ADR 0022).</param>
/// <param name="Lease">The ID of the package's lease the run holds (ADR 0022), or <c>null</c>.</param>
internal sealed record RecordVersionBody(string Version, string? Scheme, string? Metadata, string? Stage, string? RunIdentity, string? Commit = null, string? Lease = null);

/// <summary>The body of <c>POST …/leases</c> (ADR 0022).</summary>
/// <param name="Stage">The stage of the build.</param>
/// <param name="Commit">The commit the build is built from.</param>
/// <param name="RunId">The CI run's ID.</param>
/// <param name="RunAttempt">The run's attempt.</param>
/// <param name="HoldSeconds">How long to hold the lease once acquired; the server caps it.</param>
internal sealed record LeaseBody(string? Stage, string? Commit, string? RunId, string? RunAttempt, int? HoldSeconds);

/// <summary>The body of <c>PUT …/leases/{id}/base</c> (ADR 0022).</summary>
/// <param name="BaseVersion">The release base, or <c>null</c> before the first release.</param>
/// <param name="BaseCommit">The release base's commit, or <c>null</c>.</param>
/// <param name="Hotfix">Whether the build is a hotfix of the release base (ADR 0023).</param>
internal sealed record LeaseBaseBody(string? BaseVersion, string? BaseCommit, bool Hotfix = false);

/// <summary>A lease (ADR 0022).</summary>
/// <param name="Id">The lease's ID.</param>
/// <param name="State"><c>waiting</c>, <c>held</c> or <c>ended</c>.</param>
/// <param name="Position">How many live leases are ahead in the waiting line; 0 when held or ended.</param>
/// <param name="Fence">The fencing number.</param>
/// <param name="ExpiresAt">When the lease lapses without a renewal or poll.</param>
/// <param name="HoldUntil">When a held lease ends whatever the renewals.</param>
/// <param name="EndReason">Why it ended, or <c>null</c>.</param>
/// <param name="BaseSet">Whether the release base is stored.</param>
/// <param name="BaseVersion">The release base, or <c>null</c>.</param>
/// <param name="BaseCommit">The release base's commit, or <c>null</c>.</param>
/// <param name="AllocationId">The allocation made with it, or <c>null</c>.</param>
/// <param name="Hotfix">Whether the build is a hotfix of the release base (ADR 0023).</param>
/// <param name="PatchStep">The package's patch step as it counts (ADR 0023); 1 from a server without patch steps.</param>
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
    bool Hotfix = false,
    int PatchStep = 1)
{
    /// <summary>Gets a value indicating whether the lease is held.</summary>
    public bool IsHeld => this.State == "held";

    /// <summary>Gets a value indicating whether the lease has ended.</summary>
    public bool IsEnded => this.State == "ended";
}

/// <summary>The answer to <c>versions:next</c> and <c>versions:record</c>.</summary>
internal sealed record NextVersionResponse(
    string Version,
    string FullVersion,
    string Scheme,
    string Line,
    string? CurrentLine,
    bool Allocated,
    bool Reused,
    bool LineMoved,
    string? Commit = null,
    bool Hotfix = false);

/// <summary>The latest version, or <c>null</c>.</summary>
internal sealed record LatestResponse(string? Version);

/// <summary>An allocated version; in the releases list also a version only imported or observed (status <c>observed</c>).</summary>
/// <param name="Id">The allocation ID, the paging cursor; 0 for a version that was only observed.</param>
/// <param name="Version">The normalized version.</param>
/// <param name="FullVersion">The version with metadata.</param>
/// <param name="Line">Its line.</param>
/// <param name="Stage">The stage that asked for it; empty for an observed version.</param>
/// <param name="Bump">The bump that was asked for.</param>
/// <param name="Status"><c>allocated</c>, <c>seen</c>, <c>gap</c>, <c>unknown</c> or <c>observed</c>.</param>
/// <param name="Actor">Who asked.</param>
/// <param name="CreatedAt">When it was allocated, or first observed.</param>
/// <param name="Commit">The commit it was built from (ADR 0021), lower case, or <c>null</c>.</param>
/// <param name="Seen">Whether it is known to be published: seen on an expected feed, or observed on any feed or import.</param>
/// <param name="AllocationId">The allocation ID, or <c>null</c> for a version that was only observed.</param>
internal sealed record VersionEntry(
    long Id,
    string Version,
    string FullVersion,
    string Line,
    string Stage,
    string Bump,
    string Status,
    string? Actor,
    DateTime CreatedAt,
    string? Commit = null,
    bool Seen = false,
    long? AllocationId = null);

/// <summary>What the server knows about one version.</summary>
internal sealed record VersionLookup(string Version, string Status, VersionEntry? Allocation, IReadOnlyList<string> Feeds);

/// <summary>A page of versions, newest first.</summary>
/// <param name="Items">The versions: allocations by allocation, or the releases by version (<c>stable</c>, <c>withCommit</c>).</param>
/// <param name="Next">The cursor for the next page of allocations, or <c>null</c>.</param>
/// <param name="HasExpectedFeeds">Whether the package has expected feeds, so only <c>seen</c> versions are known to be published.</param>
internal sealed record VersionPage(IReadOnlyList<VersionEntry> Items, long? Next, bool HasExpectedFeeds = false);

/// <summary>A package.</summary>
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
    int PatchStep = 1);

/// <summary>Where imported versions come from.</summary>
internal sealed record ImportSource(string Type, string? Url, string? Name);

/// <summary>A version to import.</summary>
/// <param name="Version">The version.</param>
/// <param name="State"><c>listed</c>, <c>unlisted</c>, <c>yanked</c>, <c>unpublished</c>, or <c>null</c> when not known.</param>
/// <param name="PublishedAt">When it was published, or <c>null</c>.</param>
/// <param name="Commit">The commit it was built from (git tags: the tagged commit, ADR 0021), or <c>null</c>.</param>
internal sealed record ImportedVersion(string Version, string? State = null, DateTime? PublishedAt = null, string? Commit = null);

/// <summary>The body of <c>versions:import</c>; without versions (<c>null</c>, omitted), the server fetches the source itself.</summary>
internal sealed record ImportBody(ImportSource Source, IReadOnlyList<ImportedVersion>? Versions);

/// <summary>A version that wasn't imported.</summary>
internal sealed record SkippedVersion(string Version, string Reason);

/// <summary>The result of an import, with the server's warnings (e.g. from a feed it fetched).</summary>
internal sealed record ImportResult(int Imported, int AlreadyKnown, IReadOnlyList<SkippedVersion> Skipped, string? Line, string SuggestedScheme, IReadOnlyList<string>? Warnings = null);

/// <summary>A feed a package's versions are expected on, as <c>GET …/feeds</c> answers it (ADR 0017).</summary>
/// <param name="Type">The source type, e.g. <c>nuget-v3</c>.</param>
/// <param name="Url">The canonical URL.</param>
/// <param name="Name">The package's name in the feed, or <c>null</c> when it is the package's own.</param>
/// <param name="Stages">The stages whose versions are expected there, or <c>null</c> for every stage.</param>
/// <param name="Feed">The feed ID: <c>type:url</c> or <c>type:url#name</c>.</param>
internal sealed record ExpectedFeedResponse(string Type, string Url, string? Name, IReadOnlyList<string>? Stages, string Feed);

/// <summary>A feed in the body of <c>PUT …/feeds</c>.</summary>
/// <param name="Type">The source type.</param>
/// <param name="Url">The URL, or <c>null</c> for the source's public registry.</param>
/// <param name="Name">The package's name in the feed, or <c>null</c> for the package's own.</param>
/// <param name="Stages">The stages, or <c>null</c> for every stage.</param>
internal sealed record ExpectedFeedBody(string Type, string? Url, string? Name, IReadOnlyList<string>? Stages);

/// <summary>The body of <c>PUT …/feeds</c>: the package's whole list of expected feeds.</summary>
/// <param name="Feeds">The feeds; an empty list removes them all.</param>
internal sealed record ExpectedFeedsBody(IReadOnlyList<ExpectedFeedBody> Feeds);

/// <summary>What <c>POST …/feeds:sync</c> found.</summary>
/// <param name="Feeds">One entry per expected feed.</param>
/// <param name="Seen">How many allocations were newly marked seen.</param>
internal sealed record FeedSyncResponse(IReadOnlyList<FeedSyncEntryResponse> Feeds, int Seen);

/// <summary>What a sync found on one feed.</summary>
/// <param name="Feed">The feed ID.</param>
/// <param name="Found">Whether the feed has the package.</param>
/// <param name="Versions">How many versions the feed has.</param>
/// <param name="Imported">How many of them were new to Versioneer.</param>
/// <param name="Error">Why the feed couldn't be read, or <c>null</c> when it was read.</param>
internal sealed record FeedSyncEntryResponse(string Feed, bool Found, int Versions, int Imported, string? Error);

/// <summary>A feed credential, as <c>GET /v1/feed-credentials</c> lists it (ADR 0018): never with its secret.</summary>
/// <param name="Id">The ID.</param>
/// <param name="Prefix">The URL prefix it covers, e.g. <c>https://pkgs.dev.azure.com/acme/</c>.</param>
/// <param name="Scheme">How it is sent: <c>basic</c>, <c>bearer</c> or <c>token</c>.</param>
/// <param name="Username">The user name, for <c>basic</c>.</param>
/// <param name="CreatedAt">When it was added.</param>
/// <param name="UpdatedAt">When it was last replaced.</param>
/// <param name="LastUsedAt">When the server last sent it, or <c>null</c>.</param>
internal sealed record FeedCredentialResponse(long Id, string Prefix, string Scheme, string? Username, DateTime CreatedAt, DateTime UpdatedAt, DateTime? LastUsedAt);

/// <summary>The body of <c>PUT /v1/feed-credentials</c>: adds or replaces the credential for a prefix.</summary>
/// <param name="Prefix">The URL prefix.</param>
/// <param name="Scheme">How it is sent: <c>basic</c>, <c>bearer</c> or <c>token</c>.</param>
/// <param name="Username">The user name, for <c>basic</c> only.</param>
/// <param name="Secret">The password or token; never printed (<see cref="ToString"/> leaves it out).</param>
internal sealed record FeedCredentialBody(string Prefix, string Scheme, string? Username, string Secret)
{
    /// <inheritdoc/>
    public override string ToString() => $"{this.Prefix} ({this.Scheme}{(this.Username == null ? string.Empty : ", " + this.Username)})";
}

/// <summary>The body of <c>POST …/deploy-keys</c>.</summary>
internal sealed record CreateDeployKeyBody(
    string Name,
    string PublicKey,
    IReadOnlyList<string> Patterns,
    IReadOnlyList<string> Allow,
    DateTime ExpiresAt,
    IReadOnlyList<string>? AllowedNetworks,
    bool? AllowProtected);

/// <summary>A deploy key.</summary>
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
/// <param name="Code">The code, e.g. <c>LeaseHeld</c>.</param>
internal sealed record Problem(string? Title, int? Status, string? Detail, string? Code);

/// <summary>Source-generated JSON for the API types (no reflection, for Native AOT).</summary>
[JsonSourceGenerationOptions(System.Text.Json.JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(NextVersionBody))]
[JsonSerializable(typeof(RecordVersionBody))]
[JsonSerializable(typeof(LeaseBody))]
[JsonSerializable(typeof(LeaseBaseBody))]
[JsonSerializable(typeof(LeaseResponse))]
[JsonSerializable(typeof(NextVersionResponse))]
[JsonSerializable(typeof(LatestResponse))]
[JsonSerializable(typeof(VersionLookup))]
[JsonSerializable(typeof(VersionPage))]
[JsonSerializable(typeof(PackageResponse))]
[JsonSerializable(typeof(ImportBody))]
[JsonSerializable(typeof(ImportResult))]
[JsonSerializable(typeof(IReadOnlyList<ExpectedFeedResponse>))]
[JsonSerializable(typeof(ExpectedFeedsBody))]
[JsonSerializable(typeof(FeedSyncResponse))]
[JsonSerializable(typeof(FeedCredentialResponse))]
[JsonSerializable(typeof(IReadOnlyList<FeedCredentialResponse>))]
[JsonSerializable(typeof(FeedCredentialBody))]
[JsonSerializable(typeof(CreateDeployKeyBody))]
[JsonSerializable(typeof(DeployKeyResponse))]
[JsonSerializable(typeof(IReadOnlyList<DeployKeyResponse>))]
[JsonSerializable(typeof(CreateAccountBody))]
[JsonSerializable(typeof(AccountResponse))]
[JsonSerializable(typeof(IReadOnlyList<AccountResponse>))]
[JsonSerializable(typeof(IReadOnlyList<OidcIssuerResponse>))]
[JsonSerializable(typeof(ApplyTrustBody))]
[JsonSerializable(typeof(IReadOnlyList<TrustPolicyResponse>))]
[JsonSerializable(typeof(TokenResponse))]
[JsonSerializable(typeof(TokenError))]
[JsonSerializable(typeof(Problem))]
internal sealed partial class ClientJsonContext : JsonSerializerContext
{
}
