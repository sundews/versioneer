// --------------------------------------------------------------------------------------------------------------------
// <copyright file="OidcUnavailableException.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Auth.Oidc;

using System;

/// <summary>An issuer's signing keys can't be read, and none are cached.</summary>
internal sealed class OidcUnavailableException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="OidcUnavailableException"/> class.</summary>
    public OidcUnavailableException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="OidcUnavailableException"/> class.</summary>
    /// <param name="message">The message.</param>
    public OidcUnavailableException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="OidcUnavailableException"/> class.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public OidcUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
