// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PublishOutcomes.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;

/// <summary>Reads a <see cref="PublishOutcome"/> as CI systems spell a step's or job's result.</summary>
internal static class PublishOutcomes
{
    /// <summary>
    /// Parses an outcome, case-insensitively: <c>success</c>, <c>succeeded</c> or <c>succeededWithIssues</c>;
    /// <c>skipped</c>; <c>failure</c> or <c>failed</c>; <c>cancelled</c> or <c>canceled</c>. Anything else is
    /// <see cref="PublishOutcome.Unknown"/>, with a warning unless it is blank.
    /// </summary>
    /// <param name="value">The value, or <c>null</c>.</param>
    /// <param name="log">Receives the warning, or <c>null</c>.</param>
    /// <returns>The outcome.</returns>
    public static PublishOutcome Parse(string? value, Action<string>? log = null)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        var outcome = trimmed.ToUpperInvariant() switch
        {
            "SUCCESS" or "SUCCEEDED" or "SUCCEEDEDWITHISSUES" => PublishOutcome.Success,
            "SKIPPED" => PublishOutcome.Skipped,
            "FAILURE" or "FAILED" => PublishOutcome.Failure,
            "CANCELLED" or "CANCELED" => PublishOutcome.Cancelled,
            _ => PublishOutcome.Unknown,
        };
        if (outcome == PublishOutcome.Unknown && trimmed.Length > 0)
        {
            log?.Invoke($"vnr: warning: the publish outcome '{trimmed}' is unknown (expected success, skipped, failure or cancelled), so it counts as unknown.");
        }

        return outcome;
    }
}
