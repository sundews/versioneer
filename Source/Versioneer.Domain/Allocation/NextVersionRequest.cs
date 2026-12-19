// --------------------------------------------------------------------------------------------------------------------
// <copyright file="NextVersionRequest.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Allocation;

using System;
using Versioneer.Domain.Versioning;

/// <summary>
/// A request for the next version in the package's scheme (plan §9, <c>versions:next</c>, ADR 0010). Stage matching
/// stays on the client (§5.4), and so do SPP's modes that take nothing from the counter.
/// </summary>
/// <param name="Ecosystem">The ecosystem, e.g. <c>nuget</c>.</param>
/// <param name="Name">The package name.</param>
/// <param name="Scheme">
/// The scheme, e.g. <c>three-part</c>. Required while the package has none; afterwards a check that fails with
/// <see cref="VersioningError.SchemeMismatch"/>.
/// </param>
/// <param name="Base">The base version (<c>1.2</c>, <c>1.2.3</c>), or <c>null</c> to use the package's current line.</param>
/// <param name="Bump">The bump, taken from the current run.</param>
/// <param name="Stage">The stage name.</param>
/// <param name="IsStable">Whether this is a stable build.</param>
/// <param name="PrereleaseFormat">The prerelease format.</param>
/// <param name="Prefix">The prerelease prefix.</param>
/// <param name="Postfix">The prerelease postfix.</param>
/// <param name="Metadata">The build metadata.</param>
/// <param name="MetadataFormat">The metadata format.</param>
/// <param name="Parameter">The value of <c>{Parameter}</c>.</param>
/// <param name="RunIdentity">The CI run, so a re-run gets the same version (plan §3.4). Taken from the access token.</param>
/// <param name="Actor">Who asked: the deploy key, trust policy or admin. Stored with the allocation.</param>
/// <param name="AccountId">The account the package is created under if it doesn't exist yet.</param>
/// <param name="Commit">
/// The commit the version is built from (ADR 0021, ADR 0022), stored with a stable allocation: the client's, else the
/// OIDC token's <c>sha</c>. Prereleases store nothing.
/// </param>
/// <param name="LeaseId">
/// The package's lease the caller holds (ADR 0022), or <c>null</c>. With it, a stable request bumps from the release base
/// stored on the lease and ends the lease; without it, a stable request fails with <see cref="VersioningError.LeaseHeld"/>
/// while another run holds the lease.
/// </param>
/// <param name="HotfixBase">
/// For a prerelease without a lease (ADR 0023): the release base the client found the build to be a hotfix of, so the
/// prerelease previews the base's next patch instead of the next ordinary one. A stable request can't carry it: a stable
/// hotfix takes the lease's base.
/// </param>
/// <param name="HotfixBaseCommit">The commit of <paramref name="HotfixBase"/>, when the client knows it.</param>
public sealed record NextVersionRequest(
    string Ecosystem,
    string Name,
    string? Scheme,
    string? Base,
    Bump Bump,
    string Stage,
    bool IsStable,
    string? PrereleaseFormat = null,
    string? Prefix = null,
    string? Postfix = null,
    string? Metadata = null,
    string? MetadataFormat = null,
    string? Parameter = null,
    string? RunIdentity = null,
    string? Actor = null,
    long? AccountId = null,
    string? Commit = null,
    Guid? LeaseId = null,
    string? HotfixBase = null,
    string? HotfixBaseCommit = null);
