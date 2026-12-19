// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ManagementException.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Management;

using System;

/// <summary>A management request that can't be served. Mapped to an RFC 9457 problem by the server.</summary>
public sealed class ManagementException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="ManagementException"/> class.</summary>
    /// <param name="error">The error.</param>
    /// <param name="message">A message for the client.</param>
    public ManagementException(ManagementError error, string message)
        : base(message)
    {
        this.Error = error;
    }

    /// <summary>Initializes a new instance of the <see cref="ManagementException"/> class.</summary>
    public ManagementException()
        : this(ManagementError.InvalidRequest, "The request is invalid.")
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ManagementException"/> class.</summary>
    /// <param name="message">A message for the client.</param>
    public ManagementException(string message)
        : this(ManagementError.InvalidRequest, message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ManagementException"/> class.</summary>
    /// <param name="message">A message for the client.</param>
    /// <param name="innerException">The inner exception.</param>
    public ManagementException(string message, Exception innerException)
        : base(message, innerException)
    {
        this.Error = ManagementError.InvalidRequest;
    }

    /// <summary>Gets the error.</summary>
    public ManagementError Error { get; }
}
