// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TestRepositories.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Versioneer.Client.Runs;

/// <summary>
/// Scratch git repositories in a folder of their own: bare remotes and clones that act as runners. Every git process
/// they start ignores the machine's git configuration (<c>GIT_CONFIG_NOSYSTEM=1</c>, <c>GIT_CONFIG_GLOBAL</c> an empty
/// file) and has its own identity, so signing, hooks paths or aliases of the developer's configuration don't leak in.
/// </summary>
internal sealed class TestRepositories : IDisposable
{
    /// <summary>The name and email of the scratch identity.</summary>
    public const string Name = "vnr test";

    /// <summary>The email of the scratch identity.</summary>
    public const string Email = "vnr@example.com";

    private TestRepositories(string root)
    {
        this.Root = root;
        var global = Path.Combine(root, "empty.gitconfig");
        File.WriteAllText(global, string.Empty);
        this.Environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_CONFIG_GLOBAL"] = global,
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GIT_AUTHOR_NAME"] = Name,
            ["GIT_AUTHOR_EMAIL"] = Email,
            ["GIT_COMMITTER_NAME"] = Name,
            ["GIT_COMMITTER_EMAIL"] = Email,
        };
    }

    /// <summary>Gets the folder that holds the repositories.</summary>
    public string Root { get; }

    /// <summary>Gets the environment of the git processes, also for the code under test.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; }

    /// <summary>Creates the folder.</summary>
    /// <param name="prefix">The folder name's prefix.</param>
    /// <returns>The repositories.</returns>
    public static TestRepositories Create(string prefix = "vnr-repos-") => new(Directory.CreateTempSubdirectory(prefix).FullName);

    /// <summary>Deletes a folder of repositories, also git's read-only object files.</summary>
    /// <param name="directory">The folder.</param>
    public static void DeleteRepository(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(directory, true);
    }

    /// <summary>Gets the path of a repository in the folder.</summary>
    /// <param name="name">The repository's name.</param>
    /// <returns>The path.</returns>
    public string PathOf(string name) => Path.Combine(this.Root, name);

    /// <summary>Runs git in a repository.</summary>
    /// <param name="directory">The repository.</param>
    /// <param name="arguments">The arguments.</param>
    /// <returns>The exit code, standard output and standard error.</returns>
    public Task<(int ExitCode, string Output, string Error)> RunGitAsync(string directory, params string[] arguments) =>
        Processes.RunAsync(
            "git",
            directory,
            this.Environment,
            null,
            CancellationToken.None,
            ["-c", $"user.name={Name}", "-c", $"user.email={Email}", "-c", "commit.gpgsign=false", "-c", "tag.gpgsign=false", .. arguments]);

    /// <summary>Runs git in a repository and requires it to succeed.</summary>
    /// <param name="directory">The repository.</param>
    /// <param name="arguments">The arguments.</param>
    /// <returns>The standard output, trimmed.</returns>
    public async Task<string> GitAsync(string directory, params string[] arguments)
    {
        var (exitCode, output, error) = await this.RunGitAsync(directory, arguments);
        exitCode.Should().Be(0, $"git {string.Join(' ', arguments)} failed: {error}");
        return output.Trim();
    }

    /// <summary>Creates a bare repository, the remote, with the branch <c>main</c>.</summary>
    /// <param name="name">The repository's name.</param>
    /// <returns>Its path.</returns>
    public async Task<string> CreateBareAsync(string name = "remote.git")
    {
        var path = this.PathOf(name);
        Directory.CreateDirectory(path);
        await this.GitAsync(path, "init", "--bare", "-q", "-b", "main");
        return path;
    }

    /// <summary>Creates a repository with the branch <c>main</c> and no remote.</summary>
    /// <param name="name">The repository's name.</param>
    /// <returns>Its path.</returns>
    public async Task<string> InitAsync(string name)
    {
        var path = this.PathOf(name);
        Directory.CreateDirectory(path);
        await this.GitAsync(path, "init", "-q", "-b", "main");
        return path;
    }

    /// <summary>Clones a remote through its <c>file://</c> URI, so git uses its transport (and <c>upload-pack</c>'s settings) as for a real host.</summary>
    /// <param name="remote">The remote's path.</param>
    /// <param name="name">The clone's name.</param>
    /// <returns>Its path.</returns>
    public async Task<string> CloneAsync(string remote, string name)
    {
        var path = this.PathOf(name);
        await this.GitAsync(this.Root, "clone", "-q", new Uri(remote).AbsoluteUri, path);
        return path;
    }

    /// <summary>Commits nothing, with a message.</summary>
    /// <param name="directory">The repository.</param>
    /// <param name="message">The message.</param>
    /// <returns>The commit.</returns>
    public async Task<string> CommitAsync(string directory, string message)
    {
        await this.GitAsync(directory, "commit", "-q", "--allow-empty", "-m", message);
        return await this.GitAsync(directory, "rev-parse", "HEAD");
    }

    /// <summary>Creates a tag: annotated with a message, lightweight without one.</summary>
    /// <param name="directory">The repository.</param>
    /// <param name="name">The tag's name, e.g. <c>v.1.3.10</c>.</param>
    /// <param name="message">The message, or <c>null</c> for a lightweight tag.</param>
    /// <param name="revision">The revision to tag.</param>
    /// <returns>A task.</returns>
    public Task TagAsync(string directory, string name, string? message = null, string revision = "HEAD") =>
        message == null
            ? this.GitAsync(directory, "tag", name, revision)
            : this.GitAsync(directory, "tag", "-a", "-m", message, name, revision);

    /// <summary>Deletes the folder.</summary>
    public void Dispose() => DeleteRepository(this.Root);
}
