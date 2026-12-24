// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseStoreException.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

using System;
using System.IO;

/// <summary>A release store couldn't read or write release tags and pending markers, e.g. because git failed.</summary>
internal sealed class ReleaseStoreException : IOException
{
    /// <summary>Initializes a new instance of the <see cref="ReleaseStoreException"/> class.</summary>
    public ReleaseStoreException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ReleaseStoreException"/> class.</summary>
    /// <param name="message">The message.</param>
    public ReleaseStoreException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ReleaseStoreException"/> class.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public ReleaseStoreException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
