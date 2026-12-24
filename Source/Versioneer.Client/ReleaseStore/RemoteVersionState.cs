// --------------------------------------------------------------------------------------------------------------------
// <copyright file="RemoteVersionState.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

/// <summary>
/// The release tag and the pending marker of one version on the remote, found by parsed version, so an equivalent
/// name such as <c>v.1.3.1.0</c> counts for 1.3.1.
/// </summary>
/// <param name="TagRef">The release tag's ref, or <c>null</c> when there is none.</param>
/// <param name="TagObjectId">The release tag's object, or <c>null</c>.</param>
/// <param name="TagCommit">The commit the release tag peels to, or <c>null</c>.</param>
/// <param name="MarkerRef">The pending marker's ref, or <c>null</c> when there is none.</param>
/// <param name="MarkerObjectId">The pending marker's object, or <c>null</c>.</param>
/// <param name="MarkerCommit">The commit the pending marker peels to, or <c>null</c> when it is unknown (the remote gave no peeled line).</param>
internal sealed record RemoteVersionState(
    string? TagRef,
    string? TagObjectId,
    string? TagCommit,
    string? MarkerRef,
    string? MarkerObjectId,
    string? MarkerCommit)
{
    /// <summary>Gets the state of a version that has neither a release tag nor a pending marker.</summary>
    public static RemoteVersionState None { get; } = new(null, null, null, null, null, null);

    /// <summary>Gets a value indicating whether the version has a release tag.</summary>
    public bool HasTag => this.TagObjectId != null;

    /// <summary>Gets a value indicating whether the version has a pending marker.</summary>
    public bool HasMarker => this.MarkerObjectId != null;
}
