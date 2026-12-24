// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Builds.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.Configuration;
using Versioneer.Client.Manifests;
using Versioneer.Client.Output;
using Versioneer.Client.Runs;
using Versioneer.Domain.Versioning;

/// <summary>
/// What the commands that version a build share (<c>vnr prepare</c>, <c>vnr conclude</c>, <c>vnr complete</c>): options
/// CI may pass blank, the commit that is built, the base before the first release, the text the bump regexes match,
/// and writing the version into manifests and outputs.
/// </summary>
internal static class Builds
{
    /// <summary>
    /// Reads an option CI may pass blank: an unset output expands to an empty string, and <c>""</c> or <c>''</c> are blank
    /// too.
    /// </summary>
    /// <param name="value">The option.</param>
    /// <returns>The trimmed value, or <c>null</c> when it is blank.</returns>
    internal static string? OptionValue(string? value) =>
        value?.Trim().Trim('"', '\'').Trim() is { Length: > 0 } trimmed ? trimmed : null;

    /// <summary>
    /// Releases a lease, best effort, when the package is known; a lease released already in this session isn't
    /// released again.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="package">The <c>--package</c> option.</param>
    /// <param name="id">The lease's ID.</param>
    /// <returns>A task.</returns>
    internal static async Task ReleaseLeaseAsync(Session session, string? package, Guid id)
    {
        string resolved;
        try
        {
            resolved = session.Package(package);
        }
        catch (FormatException exception)
        {
            session.Log($"vnr: warning: couldn't release the lease {id}: {exception.Message}");
            return;
        }

        await Leases.ReleaseAsync(session, resolved, id).ConfigureAwait(false);
    }

    /// <summary>Checks the manifests <see cref="Finish"/> writes, before a version is reserved for them.</summary>
    /// <param name="session">The session.</param>
    /// <param name="write">The <c>--write</c> option.</param>
    /// <exception cref="FormatException">A manifest doesn't exist or can't be updated.</exception>
    internal static void CheckManifests(Session session, IReadOnlyList<string>? write)
    {
        foreach (var manifest in ManifestsToWrite(session, write))
        {
            Manifests.CheckWritable(manifest);
        }
    }

    /// <summary>Writes manifests and outputs; prints the full version when there are no output formats.</summary>
    /// <param name="session">The session.</param>
    /// <param name="write">The <c>--write</c> option.</param>
    /// <param name="outputFormats">The output formats.</param>
    /// <param name="outputFile">The output file.</param>
    /// <param name="output">The version.</param>
    internal static void Finish(Session session, IReadOnlyList<string>? write, IReadOnlyList<string>? outputFormats, string? outputFile, VersionOutput output)
    {
        foreach (var manifest in ManifestsToWrite(session, write))
        {
            Manifests.WriteVersion(manifest, output.FullVersion);
            session.Log($"Wrote {output.FullVersion} to {Path.GetRelativePath(session.Context.WorkingDirectory, manifest)}.");
        }

        if (outputFormats is { Count: > 0 })
        {
            OutputFormats.Write(outputFormats, outputFile == null ? null : session.Context.FullPath(outputFile), output, session.Context.Out);
        }
        else
        {
            session.Context.Out.WriteLine(output.FullVersion);
        }
    }

    /// <summary>
    /// Gets the commit a version is built from (ADR 0021): <c>--commit</c> (a full commit name, or a revision git
    /// resolves), else git's <c>HEAD</c>, the commit that is built, else the CI's commit outside a repository; none
    /// otherwise. Warns when the CI's commit isn't <c>HEAD</c> (a job that checked out another ref).
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="option">The <c>--commit</c> option.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The commit in lower case, or <c>null</c>, and its source for messages.</returns>
    /// <exception cref="FormatException"><c>--commit</c> names no commit.</exception>
    internal static async Task<(string? Commit, string Source)> CommitWithSourceAsync(Session session, string? option, CancellationToken cancellationToken)
    {
        var directory = session.Context.WorkingDirectory;
        if (OptionValue(option) is { } value)
        {
            var commit = CommitSha.TryNormalize(value, out var normalized)
                ? normalized
                : await Git.ResolveCommitAsync(directory, value, cancellationToken).ConfigureAwait(false)
                    ?? throw new FormatException($"--commit '{value}' isn't a commit: give its full name (40 or 64 hex digits), or a revision of the repository vnr runs in.");
            return (commit, "--commit");
        }

        string? fromCi = null;
        if (session.Run?.Commit is { } ciCommit)
        {
            if (CommitSha.TryNormalize(ciCommit, out var normalized))
            {
                fromCi = normalized;
            }
            else
            {
                session.Log($"vnr: warning: the CI's commit '{ciCommit}' isn't a full commit name; it is ignored.");
            }
        }

        if (await Git.ResolveCommitAsync(directory, "HEAD", cancellationToken).ConfigureAwait(false) is { } head)
        {
            if (fromCi != null && fromCi != head)
            {
                session.Log($"vnr: warning: the CI's commit {ReleaseBase.Short(fromCi)} isn't HEAD {ReleaseBase.Short(head)}, which is checked out and built here; vnr uses HEAD. A server that checks the commit against the CI's OIDC token refuses it (CommitMismatch).");
            }

            return (head, "git's HEAD");
        }

        return fromCi != null ? (fromCi, $"the CI ({session.Run!.Provider})") : (null, "none");
    }

    /// <summary>Gets the base version before the first release: <c>--base</c>, else <c>base</c> in <c>versioneer.yml</c>.</summary>
    /// <param name="session">The session.</param>
    /// <param name="option">The <c>--base</c> option.</param>
    /// <returns>The base, or <c>null</c>.</returns>
    /// <exception cref="FormatException">The manifest <c>base.from</c> names has no version.</exception>
    internal static string? Base(Session session, string? option)
    {
        if (option != null)
        {
            return option;
        }

        var setting = session.Config.Base;
        if (setting?.From is { } from)
        {
            return Manifests.ReadVersion(session.ConfigRelative(from))
                ?? throw new FormatException($"{from} has no version to use as the base. Set one, or remove base.");
        }

        return setting?.Version;
    }

    /// <summary>Gets the text the bump regexes match: <c>--bump-input</c>, else the commit message when regexes are configured.</summary>
    /// <param name="session">The session.</param>
    /// <param name="bumpInput">The <c>--bump-input</c> option: the text, or <c>&lt;file</c>.</param>
    /// <param name="bumpConfig">The configured bump sources.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The text, or <c>null</c>.</returns>
    internal static async Task<string?> CommitMessageAsync(Session session, string? bumpInput, BumpConfig? bumpConfig, CancellationToken cancellationToken)
    {
        if (bumpInput is { } input)
        {
            var trimmed = input.TrimStart();
            return trimmed.StartsWith('<')
                ? await File.ReadAllTextAsync(session.Context.FullPath(trimmed[1..].Trim()), cancellationToken).ConfigureAwait(false)
                : input;
        }

        if (bumpConfig == null || bumpConfig.CommitMessage.Count == 0)
        {
            return null;
        }

        return session.Run?.CommitMessage ?? await Git.HeadCommitMessageAsync(session.Context.WorkingDirectory, cancellationToken).ConfigureAwait(false);
    }

    private static IEnumerable<string> ManifestsToWrite(Session session, IReadOnlyList<string>? write) =>
        write is { Count: > 0 } ? write.Select(session.Context.FullPath) : session.Config.Write.Select(session.ConfigRelative);
}
