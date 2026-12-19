// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedVersion.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds;

using System;

/// <summary>A version a feed has, with its state and, when the registry says, when it was published.</summary>
/// <param name="Version">The version as the registry writes it, e.g. <c>1.2.3-beta.1</c>.</param>
/// <param name="State">The state.</param>
/// <param name="PublishedAt">When it was published, or <c>null</c> if the registry doesn't say.</param>
public sealed record FeedVersion(string Version, FeedVersionState State, DateTimeOffset? PublishedAt)
{
    /// <summary>Gets the state's name in the API: <c>listed</c>, <c>unlisted</c>, <c>yanked</c> or <c>unpublished</c>.</summary>
    public string StateName => StateNameOf(this.State);

    /// <summary>Gets a state's name in the API.</summary>
    /// <param name="state">The state.</param>
    /// <returns>The name.</returns>
    public static string StateNameOf(FeedVersionState state) => state switch
    {
        FeedVersionState.Unlisted => "unlisted",
        FeedVersionState.Yanked => "yanked",
        FeedVersionState.Unpublished => "unpublished",
        _ => "listed",
    };
}
