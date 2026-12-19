// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TrustPolicyMatch.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Trust;

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

/// <summary>
/// What a trust policy matches in a CI job's identity (plan §7.1). The repository is required; workflows, refs and
/// environments are optional lists, and a job matches when its value matches one entry of each list that is given.
/// Entries may use <c>*</c>, which matches any characters, <c>/</c> included. Repositories and environments are
/// matched ignoring case (as GitHub and GitLab treat them), workflows and refs exactly.
/// </summary>
public sealed record TrustPolicyMatch
{
    private TrustPolicyMatch(string repository, IReadOnlyList<string>? workflows, IReadOnlyList<string>? refs, IReadOnlyList<string>? environments)
    {
        this.Repository = repository;
        this.Workflows = workflows;
        this.Refs = refs;
        this.Environments = environments;
    }

    /// <summary>Gets the repository, e.g. <c>sundews/Sundew.Packaging</c> or <c>sundews/*</c>.</summary>
    public string Repository { get; }

    /// <summary>Gets the workflows, or <c>null</c> for any.</summary>
    public IReadOnlyList<string>? Workflows { get; }

    /// <summary>Gets the refs, or <c>null</c> for any.</summary>
    public IReadOnlyList<string>? Refs { get; }

    /// <summary>Gets the environments, or <c>null</c> for any (including none).</summary>
    public IReadOnlyList<string>? Environments { get; }

    /// <summary>Gets a value indicating whether the repository is one repository rather than a pattern.</summary>
    public bool IsExactRepository => !this.Repository.Contains('*', StringComparison.Ordinal);

    /// <summary>
    /// Gets the repository's owner: the path before the last <c>/</c> that comes before any <c>*</c>
    /// (<c>sundews</c> for <c>sundews/*</c>, <c>group/subgroup</c> for a GitLab project), or <c>null</c> if it has none.
    /// </summary>
    public string? Owner
    {
        get
        {
            var star = this.Repository.IndexOf('*', StringComparison.Ordinal);
            var end = star >= 0 ? star : this.Repository.Length;
            var slash = end == 0 ? -1 : this.Repository.LastIndexOf('/', end - 1);
            return slash > 0 ? this.Repository[..slash] : null;
        }
    }

    /// <summary>Creates a match, checking its entries.</summary>
    /// <param name="repository">The repository: an exact path, or one with <c>*</c> after a fixed owner (<c>sundews/*</c>).</param>
    /// <param name="workflows">The workflows, or <c>null</c>.</param>
    /// <param name="refs">The refs, or <c>null</c>.</param>
    /// <param name="environments">The environments, or <c>null</c>.</param>
    /// <param name="match">The match.</param>
    /// <param name="error">Why it was rejected.</param>
    /// <returns><c>true</c> if valid.</returns>
    public static bool TryCreate(
        string? repository,
        IReadOnlyList<string>? workflows,
        IReadOnlyList<string>? refs,
        IReadOnlyList<string>? environments,
        [NotNullWhen(true)] out TrustPolicyMatch? match,
        [NotNullWhen(false)] out string? error)
    {
        match = null;
        repository = repository?.Trim();
        if (string.IsNullOrEmpty(repository))
        {
            error = "'repository' is required, e.g. sundews/Sundew.Packaging or sundews/*.";
            return false;
        }

        // A wildcard may only follow a fixed owner, so a policy never trusts every repository of an issuer.
        var star = repository.IndexOf('*', StringComparison.Ordinal);
        if (star >= 0 && repository.IndexOf('/', StringComparison.Ordinal) is var slash && (slash <= 0 || slash > star))
        {
            error = $"'{repository}': a '*' may only follow a fixed owner, e.g. sundews/*.";
            return false;
        }

        if (!TryList("workflow", workflows, out var workflowList, out error)
            || !TryList("ref", refs, out var refList, out error)
            || !TryList("environment", environments, out var environmentList, out error))
        {
            return false;
        }

        match = new TrustPolicyMatch(repository, workflowList, refList, environmentList);
        return true;
    }

    /// <summary>Gets a value indicating whether a job's identity matches.</summary>
    /// <param name="identity">The identity.</param>
    /// <returns><c>true</c> if it matches.</returns>
    public bool Matches(WorkloadIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return Glob.IsMatch(this.Repository, identity.Repository, ignoreCase: true)
            && Any(this.Workflows, identity.Workflow, ignoreCase: false)
            && Any(this.Refs, identity.Ref, ignoreCase: false)
            && Any(this.Environments, identity.Environment, ignoreCase: true);
    }

    /// <inheritdoc/>
    public bool Equals(TrustPolicyMatch? other) =>
        other != null
        && string.Equals(this.Repository, other.Repository, StringComparison.OrdinalIgnoreCase)
        && SameList(this.Workflows, other.Workflows)
        && SameList(this.Refs, other.Refs)
        && SameList(this.Environments, other.Environments);

    /// <inheritdoc/>
    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(this.Repository);

    private static bool Any(IReadOnlyList<string>? patterns, string? value, bool ignoreCase) =>
        patterns == null || (value != null && patterns.Any(x => Glob.IsMatch(x, value, ignoreCase)));

    private static bool SameList(IReadOnlyList<string>? left, IReadOnlyList<string>? right) =>
        left == null ? right == null : right != null && left.SequenceEqual(right, StringComparer.Ordinal);

    private static bool TryList(string name, IReadOnlyList<string>? values, out IReadOnlyList<string>? list, [NotNullWhen(false)] out string? error)
    {
        list = null;
        error = null;
        if (values == null)
        {
            return true;
        }

        var trimmed = values.Select(x => x?.Trim() ?? string.Empty).ToList();
        if (trimmed.Count == 0 || trimmed.Any(x => x.Length == 0))
        {
            error = $"'{name}' needs at least one non-empty entry, or leave it out to match any.";
            return false;
        }

        list = [.. trimmed.Distinct(StringComparer.Ordinal)];
        return true;
    }
}
