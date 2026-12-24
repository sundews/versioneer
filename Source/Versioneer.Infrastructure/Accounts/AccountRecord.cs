// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AccountRecord.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Accounts;

using System;
using Versioneer.Domain.Names;

/// <summary>A user or organization (plan §5.1).</summary>
/// <param name="Id">The ID.</param>
/// <param name="Name">The name, unique ignoring case.</param>
/// <param name="Kind"><c>user</c> or <c>organization</c>.</param>
/// <param name="CreatedAt">When it was created.</param>
public sealed record AccountRecord(long Id, string Name, string Kind, DateTime CreatedAt);

/// <summary>A name claim (plan §6).</summary>
/// <param name="Id">The ID.</param>
/// <param name="AccountId">The owning account.</param>
/// <param name="Pattern">The pattern.</param>
/// <param name="ProtectedOverride">Whether an admin allowed it to overlap a protected name.</param>
/// <param name="CreatedAt">When it was created.</param>
public sealed record ClaimRecord(long Id, long AccountId, ClaimPattern Pattern, bool ProtectedOverride, DateTime CreatedAt);

/// <summary>An entry of the append-only audit log.</summary>
/// <param name="Id">The ID.</param>
/// <param name="At">When it happened.</param>
/// <param name="Actor">Who did it.</param>
/// <param name="Action">What was done, e.g. <c>claim.created</c>.</param>
/// <param name="Target">What it was done to, e.g. <c>nuget/Sundew*</c>.</param>
/// <param name="Details">Details as a JSON object, or <c>null</c>.</param>
public sealed record AuditEvent(long Id, DateTime At, string Actor, string Action, string Target, string? Details);
