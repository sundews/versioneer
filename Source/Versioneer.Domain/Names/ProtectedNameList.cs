// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ProtectedNameList.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Names;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Well-known name patterns that only a verified owner may claim (plan §6.3, <c>Versioneer.Server/protected-names.yaml</c>).
/// Verification by domain or GitHub organization arrives with sign-in (Phase 7); until then a claim that overlaps a
/// protected pattern needs an admin override.
/// </summary>
public sealed class ProtectedNameList
{
    private readonly IReadOnlyList<ProtectedName> entries;

    /// <summary>Initializes a new instance of the <see cref="ProtectedNameList"/> class.</summary>
    /// <param name="entries">The entries.</param>
    public ProtectedNameList(IEnumerable<ProtectedName> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        this.entries = [.. entries];
    }

    /// <summary>Gets an empty list, for instances that turn protection off.</summary>
    public static ProtectedNameList Empty { get; } = new([]);

    /// <summary>Gets the entries.</summary>
    public IReadOnlyList<ProtectedName> Entries => this.entries;

    /// <summary>Finds the entry whose patterns overlap a claim.</summary>
    /// <param name="claim">The claim.</param>
    /// <returns>The entry and the overlapping pattern, or <c>null</c>.</returns>
    public (ProtectedName Entry, ClaimPattern Pattern)? FindOverlap(ClaimPattern claim)
    {
        ArgumentNullException.ThrowIfNull(claim);
        foreach (var entry in this.entries)
        {
            var pattern = entry.Patterns.FirstOrDefault(claim.Overlaps);
            if (pattern != null)
            {
                return (entry, pattern);
            }
        }

        return null;
    }
}

/// <summary>An entry of the protected-names list.</summary>
/// <param name="Name">The owner's name, e.g. <c>Microsoft</c>.</param>
/// <param name="Domains">Domains whose verification proves ownership.</param>
/// <param name="GitHubOrgs">GitHub organizations whose owners may claim the patterns.</param>
/// <param name="Patterns">The protected patterns.</param>
public sealed record ProtectedName(string Name, IReadOnlyList<string> Domains, IReadOnlyList<string> GitHubOrgs, IReadOnlyList<ClaimPattern> Patterns);
