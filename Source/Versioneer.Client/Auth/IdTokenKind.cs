// --------------------------------------------------------------------------------------------------------------------
// <copyright file="IdTokenKind.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Auth;

/// <summary>Where a CI job's OIDC token comes from (plan §7.1).</summary>
internal enum IdTokenKind
{
    /// <summary><c>VERSIONEER_ID_TOKEN</c>, e.g. from GitLab's <c>id_tokens</c>.</summary>
    Variable,

    /// <summary>GitHub Actions' token request endpoint (<c>permissions: id-token: write</c>).</summary>
    GitHub,

    /// <summary><c>buildkite-agent oidc request-token</c>.</summary>
    Buildkite,

    /// <summary><c>circleci run oidc get</c>.</summary>
    CircleCi,
}
