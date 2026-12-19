// --------------------------------------------------------------------------------------------------------------------
// <copyright file="IFeedCredentials.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds.Http;

using System;
using System.Net.Http.Headers;

/// <summary>
/// The credentials a <see cref="FeedClient"/> sends (ADR 0018): for each request, and each redirect, the Authorization
/// header for that URL, or none. A credential covers its own origin and path only, so a redirect elsewhere carries
/// no credential.
/// </summary>
public interface IFeedCredentials
{
    /// <summary>Gets the Authorization header for a URL.</summary>
    /// <param name="uri">The URL about to be requested.</param>
    /// <returns>The header, or <c>null</c> to send none.</returns>
    AuthenticationHeaderValue? HeaderFor(Uri uri);
}
