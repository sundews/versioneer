// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ManifestKind.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Manifests;

/// <summary>The kinds of manifest.</summary>
internal enum ManifestKind
{
    /// <summary>An MSBuild file.</summary>
    MsBuild,

    /// <summary><c>Cargo.toml</c>.</summary>
    Cargo,

    /// <summary><c>package.json</c>.</summary>
    PackageJson,
}
