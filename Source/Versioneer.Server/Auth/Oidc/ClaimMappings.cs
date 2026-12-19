// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ClaimMappings.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Auth.Oidc;

using System;
using System.Diagnostics.CodeAnalysis;
using Microsoft.IdentityModel.JsonWebTokens;
using Versioneer.Domain.Trust;

/// <summary>
/// Maps each issuer kind's claims onto a <see cref="WorkloadIdentity"/> (plan §7.1). An issuer's <c>ClaimMap</c>
/// overrides single fields with a claim of its own, taken as it is.
/// </summary>
internal static class ClaimMappings
{
    /// <summary>Maps a validated token.</summary>
    /// <param name="issuer">The issuer.</param>
    /// <param name="token">The token.</param>
    /// <param name="identity">The identity.</param>
    /// <param name="error">Why the token can't be mapped.</param>
    /// <returns><c>true</c> if mapped.</returns>
    public static bool TryMap(OidcIssuer issuer, JsonWebToken token, [NotNullWhen(true)] out WorkloadIdentity? identity, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(token);
        identity = null;
        string? Get(string field, Func<string?>? byKind) =>
            issuer.ClaimMap.TryGetValue(field, out var claim) ? Claim(token, claim) : byKind?.Invoke();

        var mapped = issuer.Kind switch
        {
            OidcKind.GitHub => new WorkloadIdentity(
                issuer.Name,
                Claim(token, "sub") ?? string.Empty,
                Get("repository", () => Claim(token, "repository")) ?? string.Empty,
                Get("repositoryId", () => Claim(token, "repository_id")),
                Get("owner", () => Claim(token, "repository_owner")),
                Get("ownerId", () => Claim(token, "repository_owner_id")),
                Get("ref", () => Claim(token, "ref")),
                Get("workflow", () => WorkflowPath(Claim(token, "workflow_ref"), Claim(token, "repository") + "/")),
                Get("environment", () => Claim(token, "environment")),
                Get("runId", () => Claim(token, "run_id")),
                Get("commit", () => Claim(token, "sha"))),
            OidcKind.GitLab => new WorkloadIdentity(
                issuer.Name,
                Claim(token, "sub") ?? string.Empty,
                Get("repository", () => Claim(token, "project_path")) ?? string.Empty,
                Get("repositoryId", () => Claim(token, "project_id")),
                Get("owner", () => Claim(token, "namespace_path")),
                Get("ownerId", () => Claim(token, "namespace_id")),
                Get("ref", () => GitLabRef(Claim(token, "ref"), Claim(token, "ref_type"))),
                Get("workflow", () => GitLabConfigPath(Claim(token, "ci_config_ref_uri"))),
                Get("environment", () => Claim(token, "environment")),
                Get("runId", () => Claim(token, "pipeline_id")),
                Get("commit", () => Claim(token, "sha"))),

            // Entra identifies an application in a tenant; the tenant stands in for the owner, the app for the repository.
            OidcKind.Entra => new WorkloadIdentity(
                issuer.Name,
                Claim(token, "oid") ?? Claim(token, "sub") ?? string.Empty,
                Get("repository", () => Claim(token, "azp") ?? Claim(token, "appid")) ?? string.Empty,
                Get("repositoryId", null),
                Get("owner", () => Claim(token, "tid")),
                Get("ownerId", null),
                Get("ref", null),
                Get("workflow", null),
                Get("environment", null),
                Get("runId", null),
                Get("commit", null)),
            _ => new WorkloadIdentity(
                issuer.Name,
                Claim(token, "sub") ?? string.Empty,
                Get("repository", null) ?? string.Empty,
                Get("repositoryId", null),
                Get("owner", null),
                Get("ownerId", null),
                Get("ref", null),
                Get("workflow", null),
                Get("environment", null),
                Get("runId", null),
                Get("commit", null)),
        };

        if (mapped.Repository.Length == 0)
        {
            error = $"The token has no repository claim ({(issuer.ClaimMap.TryGetValue("repository", out var claim) ? claim : DefaultRepositoryClaim(issuer.Kind))}).";
            return false;
        }

        // Without an owner claim, the owner is the repository path up to its last segment.
        if (mapped.Owner == null && mapped.Repository.LastIndexOf('/') is > 0 and var slash)
        {
            mapped = mapped with { Owner = mapped.Repository[..slash] };
        }

        identity = mapped;
        error = null;
        return true;
    }

    /// <summary>Gets the path of a workflow from GitHub's <c>workflow_ref</c>: <c>owner/repo/.github/workflows/x.yml@refs/heads/main</c>.</summary>
    /// <param name="workflowRef">The claim.</param>
    /// <param name="repositoryPrefix">The repository and a slash.</param>
    /// <returns>The path, e.g. <c>.github/workflows/x.yml</c>.</returns>
    internal static string? WorkflowPath(string? workflowRef, string repositoryPrefix)
    {
        if (workflowRef == null)
        {
            return null;
        }

        var at = workflowRef.LastIndexOf('@');
        var path = at >= 0 ? workflowRef[..at] : workflowRef;
        return path.StartsWith(repositoryPrefix, StringComparison.OrdinalIgnoreCase) ? path[repositoryPrefix.Length..] : path;
    }

    /// <summary>Gets a full ref from GitLab's <c>ref</c> (a branch or tag name) and <c>ref_type</c>.</summary>
    /// <param name="name">The ref name.</param>
    /// <param name="type"><c>branch</c> or <c>tag</c>.</param>
    /// <returns>The ref, e.g. <c>refs/heads/main</c>.</returns>
    internal static string? GitLabRef(string? name, string? type) => (name, type) switch
    {
        (null, _) => null,
        (_, "branch") => "refs/heads/" + name,
        (_, "tag") => "refs/tags/" + name,
        _ => name,
    };

    /// <summary>Gets the pipeline file from GitLab's <c>ci_config_ref_uri</c>: <c>gitlab.com/group/project//.gitlab-ci.yml@refs/heads/main</c>.</summary>
    /// <param name="uri">The claim.</param>
    /// <returns>The path, e.g. <c>.gitlab-ci.yml</c>.</returns>
    internal static string? GitLabConfigPath(string? uri)
    {
        if (uri == null)
        {
            return null;
        }

        var at = uri.LastIndexOf('@');
        var path = at >= 0 ? uri[..at] : uri;
        var separator = path.IndexOf("//", StringComparison.Ordinal);
        return separator >= 0 ? path[(separator + 2)..] : path;
    }

    private static string DefaultRepositoryClaim(OidcKind kind) => kind switch
    {
        OidcKind.GitHub => "repository",
        OidcKind.GitLab => "project_path",
        OidcKind.Entra => "azp or appid",
        _ => "ClaimMap:repository",
    };

    private static string? Claim(JsonWebToken token, string name) =>
        token.TryGetClaim(name, out var claim) && !string.IsNullOrEmpty(claim.Value) ? claim.Value : null;
}
