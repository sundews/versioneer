// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LeaseSettings.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Leases;

using System;

/// <summary>The lease times (ADR 0022): <c>Versioneer:Leases:ExpirySeconds</c> and <c>Versioneer:Leases:MaxHoldSeconds</c>.</summary>
/// <param name="Expiry">How long a held lease lives after its last renewal, and a waiting entry after its last poll.</param>
/// <param name="MaxHold">The longest a lease may be held; a longer request is capped to it.</param>
public sealed record LeaseSettings(TimeSpan Expiry, TimeSpan MaxHold)
{
    /// <summary>The hold time when the client asks for none.</summary>
    public static readonly TimeSpan DefaultHold = TimeSpan.FromMinutes(15);

    /// <summary>How long ended leases are kept, to look up why a build lost one.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(90);

    /// <summary>Gets the defaults: 120 seconds of expiry, an hour of maximum hold.</summary>
    public static LeaseSettings Default { get; } = new(TimeSpan.FromSeconds(120), TimeSpan.FromHours(1));

    /// <summary>Gets the hold time of a request: the client's, else <see cref="DefaultHold"/>, at most <see cref="MaxHold"/>.</summary>
    /// <param name="requestedSeconds">The seconds the client asked for, or <c>null</c>.</param>
    /// <returns>The hold time in whole seconds, at least one.</returns>
    public int HoldSeconds(int? requestedSeconds)
    {
        var requested = requestedSeconds is > 0 ? TimeSpan.FromSeconds(requestedSeconds.Value) : DefaultHold;
        var capped = requested < this.MaxHold ? requested : this.MaxHold;
        return Math.Max(1, (int)capped.TotalSeconds);
    }
}
