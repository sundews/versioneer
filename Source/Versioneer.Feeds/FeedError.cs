// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedError.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds;

/// <summary>Why a feed couldn't be read.</summary>
public enum FeedError
{
    /// <summary>The fetch guard refused the URL or the address it resolves to.</summary>
    NotAllowed,

    /// <summary>The registry couldn't be reached, timed out, or answered 429 or 5xx.</summary>
    Unreachable,

    /// <summary>The registry asked for credentials (401 or 403).</summary>
    Unauthorized,

    /// <summary>The registry's answer isn't what the source expects.</summary>
    InvalidResponse,

    /// <summary>A response is larger than the policy allows.</summary>
    TooLarge,
}
