// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReserveResult.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

/// <summary>The outcome of <see cref="IReleaseStore.ReserveAsync"/>.</summary>
internal abstract record ReserveResult
{
    private ReserveResult()
    {
    }

    /// <summary>The marker was created: the version is reserved by this run.</summary>
    /// <param name="ObjectId">The marker's object.</param>
    internal sealed record Created(string ObjectId) : ReserveResult;

    /// <summary>The remote already had this very marker (the same object), e.g. from a repeated call.</summary>
    /// <param name="ObjectId">The marker's object.</param>
    internal sealed record AlreadyOurs(string ObjectId) : ReserveResult;

    /// <summary>Another run took the version first: the create-only write was refused.</summary>
    /// <param name="ExistingObjectId">The object the remote's marker holds, or <c>null</c> when it couldn't be read.</param>
    internal sealed record Taken(string? ExistingObjectId) : ReserveResult;

    /// <summary>
    /// The write went through, but the remote hides the marker namespace from reads (e.g. <c>uploadpack.hideRefs</c>),
    /// so markers can't protect versions; the marker was deleted again as far as possible.
    /// </summary>
    internal sealed record Hidden : ReserveResult;

    /// <summary>The remote refused the write for another reason, e.g. <c>deny updating a hidden ref</c> or a missing permission.</summary>
    /// <param name="Reason">The reason git or the host gave.</param>
    internal sealed record Refused(string Reason) : ReserveResult;
}
