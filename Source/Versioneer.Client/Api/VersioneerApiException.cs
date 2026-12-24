// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersioneerApiException.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Api;

using System;

/// <summary>The server answered with an error, or couldn't be reached.</summary>
internal sealed class VersioneerApiException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="VersioneerApiException"/> class.</summary>
    /// <param name="status">The HTTP status, or 0 when the server couldn't be reached.</param>
    /// <param name="code">The problem's <c>code</c> (or the OAuth <c>error</c>), e.g. <c>LeaseEnded</c>.</param>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public VersioneerApiException(int status, string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        this.Status = status;
        this.Code = code;
    }

    /// <summary>Gets the HTTP status, or 0 when the server couldn't be reached.</summary>
    public int Status { get; }

    /// <summary>Gets the error code.</summary>
    public string Code { get; }
}
