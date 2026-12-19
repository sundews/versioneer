// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedException.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds;

using System;

/// <summary>A feed couldn't be read.</summary>
public sealed class FeedException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="FeedException"/> class.</summary>
    /// <param name="error">Why.</param>
    /// <param name="message">A message for people.</param>
    /// <param name="innerException">The cause, or <c>null</c>.</param>
    public FeedException(FeedError error, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        this.Error = error;
    }

    /// <summary>Initializes a new instance of the <see cref="FeedException"/> class.</summary>
    public FeedException()
        : this(FeedError.InvalidResponse, "The feed can't be read.")
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FeedException"/> class.</summary>
    /// <param name="message">A message for people.</param>
    public FeedException(string message)
        : this(FeedError.InvalidResponse, message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FeedException"/> class.</summary>
    /// <param name="message">A message for people.</param>
    /// <param name="innerException">The cause.</param>
    public FeedException(string message, Exception innerException)
        : this(FeedError.InvalidResponse, message, innerException)
    {
    }

    /// <summary>Gets why the feed couldn't be read.</summary>
    public FeedError Error { get; }
}
