// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedReadOutcome.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Feeds;

/// <summary>How reading a feed for the watcher went (<see cref="FeedFetcher.ReadAsync"/>).</summary>
internal enum FeedReadOutcome
{
    /// <summary>The feed was read and has the package.</summary>
    Read,

    /// <summary>The feed was read and doesn't have the package (yet).</summary>
    NotFound,

    /// <summary>The feed can never be read: the guard refuses it, or it wants credentials (401 or 403).</summary>
    Refused,

    /// <summary>The feed can't be read now: unreachable, timed out, or an unexpected answer.</summary>
    Failed,
}
