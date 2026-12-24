// --------------------------------------------------------------------------------------------------------------------
// <copyright file="SqlStatements.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure;

/// <summary>
/// The statements that need a provider's own SQL: inserts that skip or update an existing row, row locks, rows returned
/// by a change, the clock, lists as parameters and limits. Their parameters and columns are the same everywhere.
/// </summary>
/// <param name="Now">The database's clock in UTC, which moves during a transaction (an expression).</param>
/// <param name="CreateMigrationsTable">Creates the table of applied migrations unless it exists.</param>
/// <param name="InsertPackage">Inserts a package unless it exists: ecosystem, name, normalized name, account.</param>
/// <param name="LockPackage">Gets a package's ID and locks its row until the transaction ends: ecosystem, normalized name.</param>
/// <param name="InsertAccount">Inserts an account unless its name exists: name, normalized name, kind. Returns id and created_at.</param>
/// <param name="InsertClaim">Inserts a claim: account, ecosystem, pattern, normalized pattern, is prefix, protected override. Returns id and created_at.</param>
/// <param name="DeleteTrustPolicy">Deletes a trust policy: account, name. Returns ecosystem and pattern.</param>
/// <param name="ListTrustPins">Lists pins: account IDs, issuer or null.</param>
/// <param name="InsertTrustPin">Inserts a pin unless the path has one: account, issuer, kind, path, id.</param>
/// <param name="SetTrustPin">Inserts a pin, or changes one with another ID: account, issuer, kind, path, id.</param>
/// <param name="DeleteExpiredAssertions">Deletes assertions that expired more than 5 minutes ago.</param>
/// <param name="InsertAssertion">Inserts an assertion unless it was used: issuer, jti, expires at.</param>
/// <param name="ListAuditEvents">Lists audit events, newest first: target or null, limit.</param>
internal sealed record SqlStatements(
    string Now,
    string CreateMigrationsTable,
    string InsertPackage,
    string LockPackage,
    string InsertAccount,
    string InsertClaim,
    string DeleteTrustPolicy,
    string ListTrustPins,
    string InsertTrustPin,
    string SetTrustPin,
    string DeleteExpiredAssertions,
    string InsertAssertion,
    string ListAuditEvents);
