// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Caller.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Auth;

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Versioneer.Domain.Names;

/// <summary>Who is calling, from the access token (plan §7).</summary>
/// <param name="Subject">The token's subject: <c>deploy-key:dk_…</c>, <c>oidc:github:owner/repo</c>, <c>admin</c>, or <c>anonymous</c>.</param>
/// <param name="AccountId">The account the caller acts for, or <c>null</c>.</param>
/// <param name="IsAdmin">Whether the caller is the bootstrap admin (or anonymous development access).</param>
/// <param name="Grants">What the caller may version.</param>
/// <param name="RunIdentity">The CI run, so a re-run gets the same version (plan §3.4).</param>
/// <param name="Commit">
/// The commit from the CI job's OIDC token (its <c>sha</c>), lower case, or <c>null</c>. A request's body that names
/// another commit fails with <c>CommitMismatch</c> (ADR 0022).
/// </param>
internal sealed record Caller(string Subject, long? AccountId, bool IsAdmin, IReadOnlyList<Grant> Grants, string? RunIdentity, string? Commit = null)
{
    /// <summary>The start of a workload identity's subject (ADR 0014).</summary>
    public const string WorkloadPrefix = "oidc:";

    private const string ItemKey = "Versioneer.Caller";

    /// <summary>Gets an unauthenticated caller.</summary>
    public static Caller Anonymous { get; } = new("anonymous", null, false, [], null);

    /// <summary>Gets the caller for development with <c>Versioneer:Api:AllowAnonymous</c>: full access.</summary>
    public static Caller Development { get; } = new("anonymous", null, true, [], null);

    /// <summary>
    /// Gets the repository of a workload identity, a caller that exchanged a CI job's OIDC token (ADR 0014), whose
    /// subject is <c>oidc:&lt;issuer&gt;:&lt;repository&gt;</c>; <c>null</c> for any other caller.
    /// </summary>
    public string? WorkloadRepository =>
        this.Subject.StartsWith(WorkloadPrefix, StringComparison.Ordinal) && this.Subject.IndexOf(':', WorkloadPrefix.Length) is var colon and > 0
            ? this.Subject[(colon + 1)..]
            : null;

    /// <summary>Gets a value indicating whether the request had a valid token (or runs with development access).</summary>
    public bool IsAuthenticated => this.IsAdmin || this.Subject != Anonymous.Subject;

    /// <summary>Gets the caller of a request.</summary>
    /// <param name="context">The request.</param>
    /// <returns>The caller.</returns>
    public static Caller Of(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.TryGetValue(ItemKey, out var caller) && caller is Caller value ? value : Anonymous;
    }

    /// <summary>Sets the caller of a request.</summary>
    /// <param name="context">The request.</param>
    /// <param name="caller">The caller.</param>
    public static void Set(HttpContext context, Caller caller)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Items[ItemKey] = caller;
    }

    /// <summary>Gets a value indicating whether the caller may get versions for a package.</summary>
    /// <param name="ecosystem">The ecosystem.</param>
    /// <param name="name">The package name.</param>
    /// <param name="isStable">Whether a stable version is asked for.</param>
    /// <returns><c>true</c> if allowed.</returns>
    public bool CanVersion(string ecosystem, string name, bool isStable) =>
        this.IsAdmin || this.Grants.Any(x => x.Pattern.Matches(ecosystem, name) && (isStable ? x.Stable : x.Prerelease));

    /// <summary>Gets a value indicating whether the caller may bump a package's line.</summary>
    /// <param name="ecosystem">The ecosystem.</param>
    /// <param name="name">The package name.</param>
    /// <returns><c>true</c> if allowed.</returns>
    public bool CanBump(string ecosystem, string name) =>
        this.IsAdmin || this.Grants.Any(x => x.Pattern.Matches(ecosystem, name) && x.Bump);

    /// <summary>Gets a value indicating whether the caller may read a private package's versions.</summary>
    /// <param name="ecosystem">The ecosystem.</param>
    /// <param name="name">The package name.</param>
    /// <param name="packageAccountId">The package's account.</param>
    /// <returns><c>true</c> if allowed.</returns>
    public bool CanRead(string ecosystem, string name, long? packageAccountId) =>
        this.IsAdmin
        || (this.AccountId != null && this.AccountId == packageAccountId)
        || this.Grants.Any(x => x.Pattern.Matches(ecosystem, name));

    /// <summary>Gets the token's <c>scope</c>: <c>admin</c>, or <c>pattern:stable</c>, <c>pattern:prerelease</c> and <c>pattern:bump</c> entries.</summary>
    /// <returns>The scope.</returns>
    public string Scope() => this.IsAdmin ? "admin" : string.Join(' ', this.Grants.SelectMany(x => x.ScopeEntries()));
}

/// <summary>What a caller may version.</summary>
/// <param name="Pattern">The names.</param>
/// <param name="Stable">Whether stable versions may be allocated.</param>
/// <param name="Prerelease">Whether prereleases may be computed.</param>
/// <param name="Bump">Whether the line may be bumped.</param>
internal sealed record Grant(ClaimPattern Pattern, bool Stable, bool Prerelease, bool Bump)
{
    /// <summary>Gets the grant's entries in a token's scope.</summary>
    /// <returns>The entries.</returns>
    public IEnumerable<string> ScopeEntries()
    {
        if (this.Stable)
        {
            yield return $"{this.Pattern}:stable";
        }

        if (this.Prerelease)
        {
            yield return $"{this.Pattern}:prerelease";
        }

        if (this.Bump)
        {
            yield return $"{this.Pattern}:bump";
        }
    }

    /// <summary>Combines two grants for the same pattern.</summary>
    /// <param name="other">The other grant.</param>
    /// <returns>The grant with the permissions of both.</returns>
    public Grant Or(Grant other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return this with { Stable = this.Stable || other.Stable, Prerelease = this.Prerelease || other.Prerelease, Bump = this.Bump || other.Bump };
    }
}
