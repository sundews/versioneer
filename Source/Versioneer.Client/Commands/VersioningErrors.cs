// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersioningErrors.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using Versioneer.Domain.Versioning;

/// <summary>
/// Turns the domain's <see cref="VersioningException"/> into a <see cref="FormatException"/> with the text
/// <c>&lt;Code&gt;: &lt;message&gt;</c>, which <c>vnr</c> prints as <c>vnr: …</c> with exit code 1.
/// </summary>
internal static class VersioningErrors
{
    /// <summary>Calls the domain and converts its refusal.</summary>
    /// <typeparam name="T">The result's type.</typeparam>
    /// <param name="call">The call.</param>
    /// <returns>The result.</returns>
    /// <exception cref="FormatException">The domain refused, with its code and message.</exception>
    public static T Run<T>(Func<T> call)
    {
        ArgumentNullException.ThrowIfNull(call);
        try
        {
            return call();
        }
        catch (VersioningException exception)
        {
            throw ToFormat(exception);
        }
    }

    /// <summary>Converts a refusal.</summary>
    /// <param name="exception">The refusal.</param>
    /// <returns>The exception to throw: <c>&lt;Code&gt;: &lt;message&gt;</c>.</returns>
    public static FormatException ToFormat(VersioningException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return new FormatException($"{exception.Error}: {exception.Message}", exception);
    }
}
