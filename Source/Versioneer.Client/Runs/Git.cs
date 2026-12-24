// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Git.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Runs;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.ReleaseStore;
using Versioneer.Domain.Versioning;

/// <summary>Runs <c>git</c>.</summary>
internal static class Git
{
    /// <summary>Runs git and returns its output.</summary>
    /// <param name="workingDirectory">The folder to run in.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="arguments">The arguments.</param>
    /// <returns>The exit code, standard output and standard error; exit code -1 when git can't be started.</returns>
    public static Task<(int ExitCode, string Output, string Error)> RunAsync(string workingDirectory, CancellationToken cancellationToken, params string[] arguments) =>
        Processes.RunAsync("git", workingDirectory, new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0" }, cancellationToken, arguments);

    /// <summary>Gets the ref that is checked out: the branch, or the tag of a detached HEAD.</summary>
    /// <param name="workingDirectory">The folder.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The ref, or <c>null</c>.</returns>
    public static async Task<string?> CurrentRefAsync(string workingDirectory, CancellationToken cancellationToken)
    {
        var (exitCode, output, _) = await RunAsync(workingDirectory, cancellationToken, "symbolic-ref", "-q", "HEAD").ConfigureAwait(false);
        if (exitCode == 0 && output.Trim() is { Length: > 0 } branch)
        {
            return branch;
        }

        (exitCode, output, _) = await RunAsync(workingDirectory, cancellationToken, "describe", "--tags", "--exact-match", "HEAD").ConfigureAwait(false);
        return exitCode == 0 && output.Trim() is { Length: > 0 } tag ? $"refs/tags/{tag}" : null;
    }

    /// <summary>Gets the message of the commit that is checked out.</summary>
    /// <param name="workingDirectory">The folder.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The message, or <c>null</c>.</returns>
    public static async Task<string?> HeadCommitMessageAsync(string workingDirectory, CancellationToken cancellationToken)
    {
        var (exitCode, output, _) = await RunAsync(workingDirectory, cancellationToken, "log", "-1", "--format=%B").ConfigureAwait(false);
        return exitCode == 0 ? output.Trim() : null;
    }

    /// <summary>Gets the commit a revision names, e.g. <c>HEAD</c>, a branch, a tag or an abbreviated commit.</summary>
    /// <param name="workingDirectory">The folder.</param>
    /// <param name="revision">The revision.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The full commit name in lower case, or <c>null</c> outside a repository or for an unknown revision.</returns>
    public static async Task<string?> ResolveCommitAsync(string workingDirectory, string revision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(revision);
        if (revision.Length == 0 || revision.StartsWith('-'))
        {
            return null;
        }

        var (exitCode, output, _) = await RunAsync(workingDirectory, cancellationToken, "rev-parse", "--verify", "--quiet", revision + "^{commit}").ConfigureAwait(false);
        return exitCode == 0 && CommitSha.TryNormalize(output.Trim(), out var commit) ? commit : null;
    }

    /// <summary>Finds out whether the repository is a shallow clone.</summary>
    /// <param name="workingDirectory">The folder.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether it is shallow, or <c>null</c> outside a repository.</returns>
    /// <exception cref="ReleaseStoreException">git can't be started or can't read the repository, e.g. one another user owns.</exception>
    public static async Task<bool?> IsShallowAsync(string workingDirectory, CancellationToken cancellationToken)
    {
        var environment = new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0", ["LC_ALL"] = "C" }; // git's messages in English
        var (exitCode, output, error) = await Processes.RunAsync("git", workingDirectory, environment, cancellationToken, "rev-parse", "--is-shallow-repository").ConfigureAwait(false);
        if (exitCode == 0)
        {
            return output.Trim() == "true";
        }

        // Only this means there is no repository. Anything else must not pass for it: a prerelease would silently be
        // numbered without the releases.
        return error.Contains("not a git repository (or any", StringComparison.Ordinal)
            ? null
            : throw new ReleaseStoreException($"git can't read the repository of {workingDirectory}: {error.Trim()}");
    }

    /// <summary>Finds out whether a commit is an ancestor of another one, or the same commit.</summary>
    /// <param name="workingDirectory">The folder.</param>
    /// <param name="commit">The possible ancestor.</param>
    /// <param name="descendant">The descendant.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><c>true</c> if it is; <c>false</c> otherwise, also for a commit the clone doesn't have.</returns>
    public static async Task<bool> IsAncestorAsync(string workingDirectory, string commit, string descendant, CancellationToken cancellationToken)
    {
        var (exitCode, _, _) = await RunAsync(workingDirectory, cancellationToken, "merge-base", "--is-ancestor", commit, descendant).ConfigureAwait(false);
        return exitCode == 0;
    }

    /// <summary>
    /// Lists the commits that descend from a commit and are on the history of any of the tips, the tips included and the
    /// commit excluded (<c>git rev-list --ancestry-path ^commit tips…</c>): it is empty exactly when the commit is an
    /// ancestor of none of the tips (a tip that is the commit itself doesn't count).
    /// </summary>
    /// <param name="workingDirectory">The folder.</param>
    /// <param name="commit">The commit.</param>
    /// <param name="tips">The tips: commits, or tags git peels to commits.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The full commit names in lower case; <c>null</c> when git can't tell, e.g. for a commit the clone doesn't have.</returns>
    public static async Task<IReadOnlySet<string>?> AncestryPathAsync(string workingDirectory, string commit, IEnumerable<string> tips, CancellationToken cancellationToken)
    {
        var (exitCode, output, _) = await RunAsync(workingDirectory, cancellationToken, ["rev-list", "--ancestry-path", "^" + commit, .. tips, "--"]).ConfigureAwait(false);
        if (exitCode != 0)
        {
            return null;
        }

        var descendants = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in NormalizeNewLines(output).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (CommitSha.TryNormalize(line.Trim(), out var descendant))
            {
                descendants.Add(descendant);
            }
        }

        return descendants;
    }

    /// <summary>Lists the commits on a commit's history, the commit included (<c>git rev-list</c>).</summary>
    /// <param name="workingDirectory">The folder.</param>
    /// <param name="commit">The commit.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The full commit names in lower case; empty outside a repository or for an unknown commit.</returns>
    public static async Task<IReadOnlySet<string>> HistoryAsync(string workingDirectory, string commit, CancellationToken cancellationToken)
    {
        var (exitCode, output, _) = await RunAsync(workingDirectory, cancellationToken, "rev-list", commit, "--").ConfigureAwait(false);
        var history = new HashSet<string>(StringComparer.Ordinal);
        if (exitCode == 0)
        {
            foreach (var line in NormalizeNewLines(output).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (CommitSha.TryNormalize(line.Trim(), out var ancestor))
                {
                    history.Add(ancestor);
                }
            }
        }

        return history;
    }

    /// <summary>Normalizes line endings so regexes see the same text on every OS.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The text with <c>\n</c> line endings.</returns>
    public static string NormalizeNewLines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);
}
