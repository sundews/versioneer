// --------------------------------------------------------------------------------------------------------------------
// <copyright file="JobKind.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Feeds;

/// <summary>The kinds of job (<c>jobs.kind</c>).</summary>
public static class JobKind
{
    /// <summary>Checks the feeds for one allocation, after it was made.</summary>
    public const string Check = "check";

    /// <summary>Reads every expected feed of a package.</summary>
    public const string Sync = "sync";
}
