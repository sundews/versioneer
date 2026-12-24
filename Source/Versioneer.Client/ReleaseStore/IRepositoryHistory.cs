// --------------------------------------------------------------------------------------------------------------------
// <copyright file="IRepositoryHistory.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The history of the repository that is built: which commits it has, and which of them are on the history of a
/// commit. Commits are full names in lower case.
/// </summary>
internal interface IRepositoryHistory
{
    /// <summary>Gets the commit a revision names, e.g. <c>HEAD</c>, a branch, a tag or an abbreviated commit.</summary>
    /// <param name="revision">The revision.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The full commit name in lower case, or <c>null</c> outside a repository or for an unknown revision.</returns>
    Task<string?> ResolveRevisionAsync(string revision, CancellationToken cancellationToken);

    /// <summary>Finds out whether the repository is a shallow clone.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether it is shallow, or <c>null</c> outside a repository.</returns>
    Task<bool?> IsShallowAsync(CancellationToken cancellationToken);

    /// <summary>Gets the ref that is checked out: the branch, or the tag of a detached HEAD.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The ref, or <c>null</c>.</returns>
    Task<string?> CurrentRefAsync(CancellationToken cancellationToken);

    /// <summary>Gets the message of a commit.</summary>
    /// <param name="revision">The revision, e.g. <c>HEAD</c> or a commit.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The message, trimmed, or <c>null</c> for an unknown revision.</returns>
    Task<string?> CommitMessageAsync(string revision, CancellationToken cancellationToken);

    /// <summary>Finds which commits are on the history of a commit: its ancestors, or the commit itself.</summary>
    /// <param name="head">The commit whose history counts.</param>
    /// <param name="commits">The commits to look for.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The commits on the history, in lower case; a commit the clone doesn't have isn't on it.</returns>
    Task<IReadOnlySet<string>> InHistoryAsync(string head, IEnumerable<string> commits, CancellationToken cancellationToken);

    /// <summary>
    /// Lists the commits that descend from a commit and are on the history of any of the tips, the tips included and
    /// the commit excluded (<c>git rev-list --ancestry-path ^commit tips…</c>): the later releases on the same line.
    /// </summary>
    /// <param name="commit">The commit.</param>
    /// <param name="tips">The tips.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The commits in lower case; <c>null</c> when git can't tell, e.g. for a commit the clone doesn't have.</returns>
    Task<IReadOnlySet<string>?> DescendantsTowardsAsync(string commit, IEnumerable<string> tips, CancellationToken cancellationToken);
}
