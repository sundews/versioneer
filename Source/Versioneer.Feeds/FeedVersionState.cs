// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedVersionState.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds;

/// <summary>What a registry says about a version (ADR 0016). Every state counts as taken: the registry won't accept the version again.</summary>
public enum FeedVersionState
{
    /// <summary>Listed: installable and shown.</summary>
    Listed,

    /// <summary>Unlisted (NuGet): installable when asked for, but hidden from search.</summary>
    Unlisted,

    /// <summary>Yanked (Cargo): kept for existing lock files, not chosen for new ones.</summary>
    Yanked,

    /// <summary>Unpublished (npm): removed, and never allowed again.</summary>
    Unpublished,
}
