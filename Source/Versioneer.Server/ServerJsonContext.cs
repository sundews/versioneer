// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ServerJsonContext.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server;

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Versioneer.Domain.Allocation;
using Versioneer.Infrastructure.Accounts;
using Versioneer.Infrastructure.Feeds;
using Versioneer.Infrastructure.Packages;
using Versioneer.Server.Api;
using Versioneer.Server.Feeds;

/// <summary>Source-generated JSON metadata for every type the server reads or writes, so JSON works under Native AOT.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(ServerInfo))]
[JsonSerializable(typeof(NextVersionBody))]
[JsonSerializable(typeof(NextVersionResult))]
[JsonSerializable(typeof(RecordVersionBody))]
[JsonSerializable(typeof(ImportBody))]
[JsonSerializable(typeof(ImportResult))]
[JsonSerializable(typeof(FeedsBody))]
[JsonSerializable(typeof(ExpectedFeed))]
[JsonSerializable(typeof(List<ExpectedFeed>))]
[JsonSerializable(typeof(IReadOnlyList<ExpectedFeed>))]
[JsonSerializable(typeof(FeedSyncResult))]
[JsonSerializable(typeof(FeedCredentialBody))]
[JsonSerializable(typeof(FeedCredentialResponse))]
[JsonSerializable(typeof(List<FeedCredentialResponse>))]
[JsonSerializable(typeof(IReadOnlyList<FeedCredentialResponse>))]
[JsonSerializable(typeof(LatestResponse))]
[JsonSerializable(typeof(VersionLookup))]
[JsonSerializable(typeof(VersionPage))]
[JsonSerializable(typeof(LeaseBody))]
[JsonSerializable(typeof(LeaseBaseBody))]
[JsonSerializable(typeof(LeaseResponse))]
[JsonSerializable(typeof(LineResponse))]
[JsonSerializable(typeof(LineBody))]
[JsonSerializable(typeof(CreatePackageBody))]
[JsonSerializable(typeof(PatchPackageBody))]
[JsonSerializable(typeof(PackageResponse))]
[JsonSerializable(typeof(CreateAccountBody))]
[JsonSerializable(typeof(AccountResponse))]
[JsonSerializable(typeof(List<AccountResponse>))]
[JsonSerializable(typeof(IReadOnlyList<AccountResponse>))]
[JsonSerializable(typeof(CreateClaimBody))]
[JsonSerializable(typeof(PatchClaimBody))]
[JsonSerializable(typeof(ClaimResponse))]
[JsonSerializable(typeof(List<ClaimResponse>))]
[JsonSerializable(typeof(IReadOnlyList<ClaimResponse>))]
[JsonSerializable(typeof(CreateDeployKeyBody))]
[JsonSerializable(typeof(DeployKeyResponse))]
[JsonSerializable(typeof(List<DeployKeyResponse>))]
[JsonSerializable(typeof(IReadOnlyList<DeployKeyResponse>))]
[JsonSerializable(typeof(IReadOnlyList<AuditEvent>))]
[JsonSerializable(typeof(OidcIssuerResponse))]
[JsonSerializable(typeof(List<OidcIssuerResponse>))]
[JsonSerializable(typeof(IReadOnlyList<OidcIssuerResponse>))]
[JsonSerializable(typeof(ApplyTrustBody))]
[JsonSerializable(typeof(TrustPolicyResponse))]
[JsonSerializable(typeof(List<TrustPolicyResponse>))]
[JsonSerializable(typeof(IReadOnlyList<TrustPolicyResponse>))]
[JsonSerializable(typeof(TokenResponse))]
[JsonSerializable(typeof(TokenError))]
[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(HttpValidationProblemDetails))]
[JsonSerializable(typeof(string))]
internal sealed partial class ServerJsonContext : JsonSerializerContext
{
}
