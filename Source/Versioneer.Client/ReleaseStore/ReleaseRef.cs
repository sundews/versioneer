// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseRef.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

using NuGet.Versioning;

/// <summary>A release tag or a pending marker: a stable version the package has taken.</summary>
/// <param name="Version">The version.</param>
/// <param name="Kind">Whether it is a release tag or a pending marker.</param>
/// <param name="RefName">The full ref name, e.g. <c>refs/tags/v.1.3.20</c>.</param>
/// <param name="ObjectId">The object the ref points to: the tag object, or the commit for a lightweight tag.</param>
/// <param name="Commit">The commit it peels to, or <c>null</c> when it is unknown (e.g. no peeled line from <c>ls-remote</c>).</param>
/// <param name="Trailers">The <c>Versioneer-*</c> trailers, or <c>null</c> when they weren't read (<c>ls-remote</c>) or the tag is lightweight.</param>
/// <param name="InHeadHistory">Whether its commit is on the history of the build.</param>
internal sealed record ReleaseRef(
    NuGetVersion Version,
    ReleaseRefKind Kind,
    string RefName,
    string ObjectId,
    string? Commit,
    MarkerTrailers? Trailers,
    bool InHeadHistory);
