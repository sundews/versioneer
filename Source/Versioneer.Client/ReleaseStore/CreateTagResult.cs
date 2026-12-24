// --------------------------------------------------------------------------------------------------------------------
// <copyright file="CreateTagResult.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

/// <summary>The outcome of <see cref="IReleaseStore.CreateTagAsync"/>.</summary>
internal abstract record CreateTagResult
{
    private CreateTagResult()
    {
    }

    /// <summary>The release tag was created.</summary>
    /// <param name="ObjectId">The tag's object.</param>
    /// <param name="MarkerRef">A pending marker a run created for the version meanwhile, or <c>null</c>.</param>
    internal sealed record Created(string ObjectId, string? MarkerRef) : CreateTagResult;

    /// <summary>The remote has a release tag of the version already.</summary>
    /// <param name="TagRef">The tag's ref, which may be an equivalent name such as <c>v.1.3.1.0</c>.</param>
    /// <param name="Commit">Its commit, or <c>null</c> when it is unknown.</param>
    internal sealed record Exists(string TagRef, string? Commit) : CreateTagResult;

    /// <summary>The remote has a pending marker of the version: a run has reserved it.</summary>
    /// <param name="MarkerRef">The marker's ref.</param>
    internal sealed record Reserved(string MarkerRef) : CreateTagResult;

    /// <summary>The clone has a tag of that name at another commit, which the remote doesn't have.</summary>
    /// <param name="Commit">The local tag's commit, or <c>null</c> when it peels to none.</param>
    internal sealed record LocalDiffers(string? Commit) : CreateTagResult;
}
