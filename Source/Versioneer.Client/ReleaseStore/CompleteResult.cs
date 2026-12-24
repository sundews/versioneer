// --------------------------------------------------------------------------------------------------------------------
// <copyright file="CompleteResult.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

/// <summary>The outcome of <see cref="IReleaseStore.CompleteAsync"/>.</summary>
internal abstract record CompleteResult
{
    private CompleteResult()
    {
    }

    /// <summary>The release tag exists at the marker's commit and the marker is gone (or a warning says why not).</summary>
    /// <param name="TagObjectId">The release tag's object.</param>
    /// <param name="Atomic">Whether the tag was created and the marker deleted in one atomic push.</param>
    /// <param name="TagCreated">Whether this call created the tag; <c>false</c> when an interrupted call had created it.</param>
    /// <param name="Warning">Why the marker couldn't be deleted, or <c>null</c>; readers count a marker beside its tag as released.</param>
    internal sealed record Completed(string TagObjectId, bool Atomic, bool TagCreated, string? Warning) : CompleteResult;

    /// <summary>The release tag exists and there is no marker: an earlier call completed the release.</summary>
    /// <param name="TagRun">The <c>Versioneer-Run</c> trailer of the tag, or <c>null</c> when it has none (e.g. a lightweight tag).</param>
    /// <param name="SameRun">Whether the trailer names the given run; <c>null</c> without a run to compare with.</param>
    internal sealed record AlreadyCompleted(string? TagRun, bool? SameRun) : CompleteResult;

    /// <summary>Neither a marker nor a release tag exists: the version was never reserved, or its marker was deleted.</summary>
    internal sealed record MarkerMissing : CompleteResult;

    /// <summary>The release tag exists at another commit than the marker's.</summary>
    /// <param name="Commit">The commit of the release tag, or <c>null</c> when it is unknown.</param>
    internal sealed record TagElsewhere(string? Commit) : CompleteResult;

    /// <summary>
    /// The marker isn't the one this build reserved: its object isn't <c>--marker</c>, or, without <c>--marker</c>, its
    /// <c>Versioneer-Run</c> trailer names another run. Nothing is changed.
    /// </summary>
    /// <param name="Reason">Why.</param>
    internal sealed record NotOurs(string Reason) : CompleteResult;
}
