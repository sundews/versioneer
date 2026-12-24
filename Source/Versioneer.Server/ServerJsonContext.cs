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
using Versioneer.Infrastructure.Accounts;
using Versioneer.Server.Api;

/// <summary>Source-generated JSON metadata for every type the server reads or writes, so JSON works under Native AOT.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(ServerInfo))]
[JsonSerializable(typeof(LeaseBody))]
[JsonSerializable(typeof(LeaseResponse))]
[JsonSerializable(typeof(CreateAccountBody))]
[JsonSerializable(typeof(AccountResponse))]
[JsonSerializable(typeof(List<AccountResponse>))]
[JsonSerializable(typeof(IReadOnlyList<AccountResponse>))]
[JsonSerializable(typeof(CreateClaimBody))]
[JsonSerializable(typeof(ClaimResponse))]
[JsonSerializable(typeof(List<ClaimResponse>))]
[JsonSerializable(typeof(IReadOnlyList<ClaimResponse>))]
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
