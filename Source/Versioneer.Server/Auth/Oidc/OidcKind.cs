// --------------------------------------------------------------------------------------------------------------------
// <copyright file="OidcKind.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Auth.Oidc;

/// <summary>The kind of an OIDC issuer, which picks how its claims map onto a workload identity (plan §7.1).</summary>
internal enum OidcKind
{
    /// <summary>GitHub Actions (github.com or GitHub Enterprise Server).</summary>
    GitHub,

    /// <summary>GitLab CI (gitlab.com or self-managed).</summary>
    GitLab,

    /// <summary>Microsoft Entra ID, e.g. for Azure DevOps through a federated credential.</summary>
    Entra,

    /// <summary>Any other issuer, mapped with <c>ClaimMap</c> (Jenkins, Buildkite, CircleCI, …).</summary>
    Generic,
}
