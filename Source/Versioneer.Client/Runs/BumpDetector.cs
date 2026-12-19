// --------------------------------------------------------------------------------------------------------------------
// <copyright file="BumpDetector.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Runs;

using System;
using System.Text.RegularExpressions;
using Versioneer.Client.Configuration;

/// <summary>
/// Takes the bump from the current run (plan §3.3), never from fixed configuration: <c>--bump</c>, then the configured
/// environment variable (e.g. a workflow input), then the commit-message regexes, checked major first.
/// </summary>
internal static class BumpDetector
{
    private static readonly string[] Order = ["major", "minor", "patch"];

    /// <summary>Detects the bump.</summary>
    /// <param name="explicitBump">The <c>--bump</c> option.</param>
    /// <param name="config">The configured sources.</param>
    /// <param name="environment">Reads an environment variable.</param>
    /// <param name="commitMessage">The commit message, or <c>null</c>.</param>
    /// <returns>The bump, or <c>null</c> for none.</returns>
    /// <exception cref="FormatException">A value or regex is invalid.</exception>
    public static DetectedBump? Detect(string? explicitBump, BumpConfig? config, Func<string, string?> environment, string? commitMessage)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (!string.IsNullOrWhiteSpace(explicitBump))
        {
            return Validate(explicitBump.Trim(), "--bump");
        }

        if (config?.Input is { } variable && environment(variable) is { } input && !string.IsNullOrWhiteSpace(input))
        {
            return Validate(input.Trim(), $"${variable}");
        }

        if (config == null || commitMessage == null)
        {
            return null;
        }

        foreach (var bump in Order)
        {
            if (!config.CommitMessage.TryGetValue(bump, out var pattern))
            {
                continue;
            }

            try
            {
                if (Regex.IsMatch(commitMessage, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                {
                    return new DetectedBump(bump, "the commit message");
                }
            }
            catch (ArgumentException exception)
            {
                throw new FormatException($"The {bump} bump regex '{pattern}' is invalid: {exception.Message}", exception);
            }
        }

        return null;
    }

    private static DetectedBump? Validate(string value, string source)
    {
        var bump = value.ToLowerInvariant();
        return bump switch
        {
            "none" => null,
            "patch" or "minor" or "major" => new DetectedBump(bump, source),
            _ => throw new FormatException($"{source}: '{value}' isn't a bump. Use none, patch, minor or major."),
        };
    }
}

/// <summary>A bump and where it came from.</summary>
/// <param name="Bump"><c>patch</c>, <c>minor</c> or <c>major</c>.</param>
/// <param name="Source">Where it came from, for the log.</param>
internal sealed record DetectedBump(string Bump, string Source);
