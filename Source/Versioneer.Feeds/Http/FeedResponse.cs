// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedResponse.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds.Http;

using System;

/// <summary>A registry's answer.</summary>
/// <param name="Uri">The URL that answered, after redirects.</param>
/// <param name="NotFound">Whether it answered 404 or 410.</param>
/// <param name="Body">The body; empty when not found.</param>
public sealed record FeedResponse(Uri Uri, bool NotFound, string Body);
