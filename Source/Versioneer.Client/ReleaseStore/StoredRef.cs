// --------------------------------------------------------------------------------------------------------------------
// <copyright file="StoredRef.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

using System;
using NuGet.Versioning;

/// <summary>
/// A ref that matches the release tags' or the pending markers' pattern, whether or not it holds a version, with what
/// its object says; for the <c>vnr tag</c> tools, which also show the refs <see cref="ReleaseRef"/> leaves out.
/// </summary>
/// <param name="RefName">The full ref name, e.g. <c>refs/tags/v.1.3.20</c>.</param>
/// <param name="Kind">Whether it is named as a release tag or as a pending marker.</param>
/// <param name="Version">The version in its name, a prerelease too, or <c>null</c> when what follows the prefix isn't a version.</param>
/// <param name="ObjectId">The object the ref points to.</param>
/// <param name="ObjectType">The object's type: <c>tag</c> for an annotated tag, <c>commit</c> for a lightweight one, else e.g. <c>tree</c>.</param>
/// <param name="Commit">The commit it peels to, or <c>null</c> when it peels to none.</param>
/// <param name="Created">When it was tagged, for a lightweight tag its commit's time, or <c>null</c> when the object has no time.</param>
/// <param name="Trailers">The <c>Versioneer-*</c> trailers, or <c>null</c> when it has none.</param>
internal sealed record StoredRef(
    string RefName,
    ReleaseRefKind Kind,
    NuGetVersion? Version,
    string ObjectId,
    string ObjectType,
    string? Commit,
    DateTimeOffset? Created,
    MarkerTrailers? Trailers)
{
    /// <summary>Gets a value indicating whether the ref takes a version: a stable version at a commit, as <c>vnr conclude</c> counts it.</summary>
    public bool IsTaken => this.Version is { IsPrerelease: false } && this.Commit != null;
}
