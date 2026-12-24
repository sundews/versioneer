// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseCatalog.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

using System;
using System.Collections.Generic;
using System.Linq;
using NuGet.Versioning;
using Versioneer.Client.Runs;
using Versioneer.Domain.Versioning;

/// <summary>
/// The release tags and pending markers of a package, one entry per version, highest version first. A release tag and a
/// pending marker of the same version (also an equivalent one, such as <c>v.1.3.1.0</c> beside <c>v.1.3.1</c>) count
/// as the release tag: the version is released, and the marker is a leftover of an interrupted <c>vnr complete</c>.
/// </summary>
internal sealed record ReleaseCatalog
{
    /// <summary>Initializes a new instance of the <see cref="ReleaseCatalog"/> class.</summary>
    /// <param name="entries">The release tags and pending markers, in any order, possibly several per version.</param>
    public ReleaseCatalog(IReadOnlyList<ReleaseRef> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        this.Entries = Dedupe(entries);
    }

    /// <summary>Gets the entries, one per version, highest version first.</summary>
    public IReadOnlyList<ReleaseRef> Entries { get; }

    /// <summary>Gets the release base: the highest entry on the build's history, or <c>null</c> when there is none.</summary>
    public ReleaseRef? Base => this.Entries.FirstOrDefault(x => x.InHeadHistory);

    /// <summary>Gets every version taken, on the build's history or not, for the numbering rules.</summary>
    public IReadOnlyList<TakenVersion> Taken => [.. this.Entries.Select(x => new TakenVersion(x.Version, x.InHeadHistory))];

    /// <summary>Gets the versions with their commits, every entry whose commit is known, for <c>ReleaseBase.IsHotfixAsync</c>.</summary>
    public IEnumerable<(string Version, string Commit)> WithCommits =>
        this.Entries.Where(x => x.Commit != null).Select(x => (x.Version.ToNormalizedString(), x.Commit!));

    /// <summary>Finds the entry a run reserved or released: its <c>Versioneer-Run</c> trailer names the run, whatever the attempt.</summary>
    /// <param name="run">The run.</param>
    /// <returns>The highest such entry, or <c>null</c>.</returns>
    public ReleaseRef? FindRun(RunIdentity run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return this.Entries.FirstOrDefault(x => run.SameRun(x.Trailers?.Run));
    }

    /// <summary>Gets the entries at a commit.</summary>
    /// <param name="commit">The commit's full SHA.</param>
    /// <returns>The entries, highest version first.</returns>
    public IEnumerable<ReleaseRef> AtCommit(string commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        return this.Entries.Where(x => string.Equals(x.Commit, commit, StringComparison.OrdinalIgnoreCase));
    }

    private static List<ReleaseRef> Dedupe(IReadOnlyList<ReleaseRef> entries)
    {
        var result = new List<ReleaseRef>();
        foreach (var group in entries.GroupBy(x => x.Version, VersionComparer.Version))
        {
            var chosen = group
                .OrderBy(x => x.Kind == ReleaseRefKind.Release ? 0 : 1)
                .ThenBy(x => x.InHeadHistory ? 0 : 1)
                .ThenBy(x => x.Trailers != null ? 0 : 1)
                .ThenBy(x => x.RefName, StringComparer.Ordinal)
                .First();

            // A lightweight release tag has no trailers: the marker of the same commit still tells which run it was.
            if (chosen.Trailers == null
                && group.FirstOrDefault(x => x.Trailers != null && (chosen.Commit == null || string.Equals(x.Commit, chosen.Commit, StringComparison.OrdinalIgnoreCase))) is { } withTrailers)
            {
                chosen = chosen with { Trailers = withTrailers.Trailers };
            }

            result.Add(chosen);
        }

        result.Sort((x, y) => VersionComparer.Version.Compare(y.Version, x.Version));
        return result;
    }
}
