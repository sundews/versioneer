// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AbandonResult.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

/// <summary>The outcome of <see cref="IReleaseStore.AbandonAsync"/>.</summary>
internal abstract record AbandonResult
{
    private AbandonResult()
    {
    }

    /// <summary>The marker was this run attempt's own, and it was deleted.</summary>
    internal sealed record Deleted : AbandonResult;

    /// <summary>The marker was kept: it isn't provably this run attempt's own.</summary>
    /// <param name="Reason">Why.</param>
    internal sealed record NotOurs(string Reason) : AbandonResult;

    /// <summary>There is no marker of the version.</summary>
    internal sealed record Missing : AbandonResult;
}
