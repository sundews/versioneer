// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ScratchGit.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Versioneer.Client.ReleaseStore;
using Versioneer.Client.Runs;

/// <summary>
/// A scratch git repository with a local bare remote for running <c>vnr prepare</c> and <c>vnr conclude</c> in-process,
/// away from the machine's git configuration: no system or global configuration, an identity of
/// its own, and a release store that pushes with the same environment.
/// </summary>
internal sealed class ScratchGit
{
    private readonly Dictionary<string, string> environment;

    private ScratchGit(string directory, string remote, Dictionary<string, string> environment)
    {
        this.Directory = directory;
        this.Remote = remote;
        this.environment = environment;
    }

    /// <summary>Gets the working directory, a clone with the remote <c>origin</c>.</summary>
    public string Directory { get; }

    /// <summary>Gets the bare remote.</summary>
    public string Remote { get; }

    /// <summary>Creates the repository in <paramref name="directory"/>, with its bare remote and an empty global configuration in <paramref name="scratch"/>.</summary>
    /// <param name="directory">The working directory; it may hold files already.</param>
    /// <param name="scratch">A directory for the remote and the configuration.</param>
    /// <returns>The repository.</returns>
    public static async Task<ScratchGit> CreateAsync(string directory, string scratch)
    {
        var globalConfig = Path.Combine(scratch, "empty.gitconfig");
        File.WriteAllText(globalConfig, string.Empty);
        var git = new ScratchGit(
            directory,
            Path.Combine(scratch, "remote.git"),
            new Dictionary<string, string>(StringComparer.Ordinal) { ["GIT_CONFIG_NOSYSTEM"] = "1", ["GIT_CONFIG_GLOBAL"] = globalConfig });
        await git.GitAsync(scratch, "init", "-q", "--bare", "-b", "main", git.Remote);
        await git.GitAsync(directory, "init", "-q", "-b", "main");
        await git.GitAsync(directory, "remote", "add", "origin", git.Remote);
        return git;
    }

    /// <summary>Makes an empty commit.</summary>
    /// <param name="message">The message.</param>
    /// <returns>The commit.</returns>
    public async Task<string> CommitAsync(string message)
    {
        await this.GitAsync(this.Directory, "commit", "-q", "--allow-empty", "-m", message);
        return await this.GitAsync(this.Directory, "rev-parse", "HEAD");
    }

    /// <summary>Runs git and fails the test when it fails.</summary>
    /// <param name="workingDirectory">The working directory.</param>
    /// <param name="arguments">The arguments.</param>
    /// <returns>The output, trimmed.</returns>
    public async Task<string> GitAsync(string workingDirectory, params string[] arguments)
    {
        var variables = new Dictionary<string, string>(this.environment, StringComparer.Ordinal)
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GIT_AUTHOR_NAME"] = "vnr",
            ["GIT_AUTHOR_EMAIL"] = "vnr@example.com",
            ["GIT_COMMITTER_NAME"] = "vnr",
            ["GIT_COMMITTER_EMAIL"] = "vnr@example.com",
        };
        var (exitCode, output, error) = await Processes.RunAsync(
            "git",
            workingDirectory,
            variables,
            CancellationToken.None,
            ["-c", "user.name=vnr", "-c", "user.email=vnr@example.com", "-c", "commit.gpgsign=false", "-c", "tag.gpgsign=false", .. arguments]);
        exitCode.Should().Be(0, error);
        return output.Trim();
    }

    /// <summary>Creates the release stores of a vnr run, whose git calls use the repository's environment.</summary>
    /// <param name="variables">The run's environment, for the tagger.</param>
    /// <returns>What <see cref="Client.Commands.CommandContext.ReleaseStores"/> takes.</returns>
    public Func<ReleaseStoreSettings, (IRepositoryHistory History, IReleaseStore Store)> ReleaseStores(Func<string, string?> variables) =>
        settings =>
        {
            var history = new GitRepositoryHistory(settings.Directory);
            return (history, new GitReleaseStore(settings.Directory, settings.Naming, history, new TaggerIdentity(variables, () => DateTime.UtcNow), this.environment));
        };
}
