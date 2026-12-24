// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PushPorcelain.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

using System;
using System.Collections.Generic;
using Versioneer.Client.Runs;

/// <summary>
/// Reads the standard output of <c>git push --porcelain</c>: every status line after <c>To &lt;url&gt;</c>. A trailing
/// <c>Done</c> isn't required, since the output of a failed push is exactly what must be read; lines that aren't status
/// lines are ignored, and a ref without a line counts as failed (see <see cref="Find"/>).
/// </summary>
internal static class PushPorcelain
{
    private const string Flags = " +-*=!";

    /// <summary>Parses the output.</summary>
    /// <param name="standardOutput">The standard output of <c>git push --porcelain</c>.</param>
    /// <returns>The statuses, in the order git printed them.</returns>
    public static IReadOnlyList<PushRefStatus> Parse(string? standardOutput)
    {
        var statuses = new List<PushRefStatus>();
        if (string.IsNullOrEmpty(standardOutput))
        {
            return statuses;
        }

        var afterTo = false;
        foreach (var line in Git.NormalizeNewLines(standardOutput).Split('\n'))
        {
            if (line.StartsWith("To ", StringComparison.Ordinal))
            {
                afterTo = true;
                continue;
            }

            if (!afterTo || line.Length < 3 || line[1] != '\t' || !Flags.Contains(line[0], StringComparison.Ordinal))
            {
                continue;
            }

            var rest = line[2..];
            var tab = rest.IndexOf('\t', StringComparison.Ordinal);
            var colon = tab < 0 ? -1 : rest.IndexOf(':', StringComparison.Ordinal);
            if (tab < 0 || colon < 0 || colon > tab || colon == tab - 1)
            {
                continue;
            }

            statuses.Add(new PushRefStatus(line[0], rest[..colon], rest[(colon + 1)..tab], rest[(tab + 1)..].TrimEnd('\r')));
        }

        return statuses;
    }

    /// <summary>Finds the status of a remote ref.</summary>
    /// <param name="statuses">The statuses.</param>
    /// <param name="refName">The remote ref.</param>
    /// <returns>The status, or <c>null</c> when git printed none for it: the push failed for that ref.</returns>
    public static PushRefStatus? Find(IReadOnlyList<PushRefStatus> statuses, string refName)
    {
        ArgumentNullException.ThrowIfNull(statuses);
        PushRefStatus? found = null;
        foreach (var status in statuses)
        {
            if (string.Equals(status.To, refName, StringComparison.Ordinal))
            {
                found = status;
            }
        }

        return found;
    }
}
