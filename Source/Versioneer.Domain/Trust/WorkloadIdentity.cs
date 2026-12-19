// --------------------------------------------------------------------------------------------------------------------
// <copyright file="WorkloadIdentity.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Trust;

/// <summary>
/// Who a CI job is, from its OIDC token (plan §7.1): each issuer kind maps its own claims onto these fields, so trust
/// policies match every provider the same way.
/// </summary>
/// <param name="Issuer">The configured issuer's name, e.g. <c>github</c>.</param>
/// <param name="Subject">The token's <c>sub</c>.</param>
/// <param name="Repository">The repository path, e.g. <c>sundews/Sundew.Packaging</c> (for Entra, the application ID).</param>
/// <param name="RepositoryId">The repository's immutable ID, or <c>null</c>.</param>
/// <param name="Owner">The repository's owner: organization, user or group path (for Entra, the tenant ID).</param>
/// <param name="OwnerId">The owner's immutable ID, or <c>null</c>.</param>
/// <param name="Ref">The git ref, e.g. <c>refs/heads/main</c>, or <c>null</c>.</param>
/// <param name="Workflow">The workflow or pipeline file, e.g. <c>.github/workflows/dotnet.yml</c>, or <c>null</c>.</param>
/// <param name="Environment">The deployment environment, or <c>null</c>.</param>
/// <param name="RunId">The run's ID; a re-run keeps it (plan §3.4). <c>null</c> if the token has none.</param>
/// <param name="Commit">The commit the job runs on (GitHub's and GitLab's <c>sha</c>, ADR 0021), or <c>null</c>.</param>
public sealed record WorkloadIdentity(
    string Issuer,
    string Subject,
    string Repository,
    string? RepositoryId,
    string? Owner,
    string? OwnerId,
    string? Ref,
    string? Workflow,
    string? Environment,
    string? RunId,
    string? Commit = null)
{
    /// <summary>Describes the identity for error messages.</summary>
    /// <returns>The description.</returns>
    public string Describe()
    {
        var text = $"{this.Issuer} repository {this.Repository}";
        if (this.Ref != null)
        {
            text += $", ref {this.Ref}";
        }

        if (this.Workflow != null)
        {
            text += $", workflow {this.Workflow}";
        }

        if (this.Environment != null)
        {
            text += $", environment {this.Environment}";
        }

        return text;
    }
}
