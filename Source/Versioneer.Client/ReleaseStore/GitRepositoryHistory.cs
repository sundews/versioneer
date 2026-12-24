// --------------------------------------------------------------------------------------------------------------------
// <copyright file="GitRepositoryHistory.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.Runs;
using Versioneer.Domain.Versioning;

/// <summary>The history of a git repository, read through <see cref="Git"/>.</summary>
internal sealed class GitRepositoryHistory : IRepositoryHistory
{
    /// <summary>How many commits <see cref="InHistoryAsync"/> asks git about one by one before it lists the history.</summary>
    internal const int AncestorQueries = 16;

    private readonly string directory;

    /// <summary>Initializes a new instance of the <see cref="GitRepositoryHistory"/> class.</summary>
    /// <param name="directory">A folder in the repository.</param>
    public GitRepositoryHistory(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        this.directory = directory;
    }

    /// <inheritdoc/>
    public Task<string?> ResolveRevisionAsync(string revision, CancellationToken cancellationToken) =>
        Git.ResolveCommitAsync(this.directory, revision, cancellationToken);

    /// <inheritdoc/>
    public Task<bool?> IsShallowAsync(CancellationToken cancellationToken) => Git.IsShallowAsync(this.directory, cancellationToken);

    /// <inheritdoc/>
    public Task<string?> CurrentRefAsync(CancellationToken cancellationToken) => Git.CurrentRefAsync(this.directory, cancellationToken);

    /// <inheritdoc/>
    public async Task<string?> CommitMessageAsync(string revision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(revision);
        if (revision.Length == 0 || revision.StartsWith('-'))
        {
            return null;
        }

        var (exitCode, output, _) = await Git.RunAsync(this.directory, cancellationToken, "log", "-1", "--format=%B", revision, "--").ConfigureAwait(false);
        return exitCode == 0 ? output.Trim() : null;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlySet<string>> InHistoryAsync(string head, IEnumerable<string> commits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(head);
        ArgumentNullException.ThrowIfNull(commits);

        // Usually the first commits asked about (the newest releases) decide it, so they are asked one by one; past them
        // (a maintenance branch of a busy package) one git run lists the history instead of one run per commit.
        var found = new HashSet<string>(StringComparer.Ordinal);
        var asked = new HashSet<string>(StringComparer.Ordinal);
        IReadOnlySet<string>? history = null;
        foreach (var value in commits)
        {
            if (!CommitSha.TryNormalize(value, out var commit) || !asked.Add(commit))
            {
                continue;
            }

            if (asked.Count <= AncestorQueries)
            {
                if (await Git.IsAncestorAsync(this.directory, commit, head, cancellationToken).ConfigureAwait(false))
                {
                    found.Add(commit);
                }

                continue;
            }

            history ??= await Git.HistoryAsync(this.directory, head, cancellationToken).ConfigureAwait(false);
            if (history.Contains(commit))
            {
                found.Add(commit);
            }
        }

        return found;
    }

    /// <inheritdoc/>
    public Task<IReadOnlySet<string>?> DescendantsTowardsAsync(string commit, IEnumerable<string> tips, CancellationToken cancellationToken) =>
        Git.AncestryPathAsync(this.directory, commit, tips, cancellationToken);
}
