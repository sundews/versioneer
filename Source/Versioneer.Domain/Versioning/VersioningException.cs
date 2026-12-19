// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersioningException.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

using System;

/// <summary>A version request that can't be served. Mapped to an RFC 9457 problem by the server.</summary>
public sealed class VersioningException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="VersioningException"/> class.</summary>
    /// <param name="error">The error.</param>
    /// <param name="message">A message for the client.</param>
    public VersioningException(VersioningError error, string message)
        : base(message)
    {
        this.Error = error;
    }

    /// <summary>Initializes a new instance of the <see cref="VersioningException"/> class.</summary>
    public VersioningException()
        : this(VersioningError.InvalidRequest, "The request is invalid.")
    {
    }

    /// <summary>Initializes a new instance of the <see cref="VersioningException"/> class.</summary>
    /// <param name="message">A message for the client.</param>
    public VersioningException(string message)
        : this(VersioningError.InvalidRequest, message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="VersioningException"/> class.</summary>
    /// <param name="message">A message for the client.</param>
    /// <param name="innerException">The inner exception.</param>
    public VersioningException(string message, Exception innerException)
        : base(message, innerException)
    {
        this.Error = VersioningError.InvalidRequest;
    }

    /// <summary>Gets the error.</summary>
    public VersioningError Error { get; }

    /// <summary>Gets how long the client should wait before it tries again, for <see cref="VersioningError.LeaseHeld"/>; otherwise <c>null</c>.</summary>
    public TimeSpan? RetryAfter { get; init; }
}
