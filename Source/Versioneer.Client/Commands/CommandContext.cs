// --------------------------------------------------------------------------------------------------------------------
// <copyright file="CommandContext.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.ReleaseStore;

/// <summary>
/// What a command reads from and writes to. Results (the version, a token) go to <see cref="Out"/> so scripts can
/// capture them; everything else goes to <see cref="Error"/>.
/// </summary>
internal sealed class CommandContext
{
    /// <summary>Gets standard output.</summary>
    public required TextWriter Out { get; init; }

    /// <summary>Gets standard error.</summary>
    public required TextWriter Error { get; init; }

    /// <summary>Gets a function reading an environment variable.</summary>
    public required Func<string, string?> Environment { get; init; }

    /// <summary>Gets the folder the command runs in.</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>Gets the HTTP handler; replaced in tests.</summary>
    public HttpMessageHandler? Handler { get; init; }

    /// <summary>Gets the wait between retries; replaced in tests.</summary>
    public Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }

    /// <summary>
    /// Gets what starts the lease keeper (ADR 0022) with the given <c>vnr</c> arguments and variables; replaced in tests,
    /// which run it in-process. By default, <see cref="LeaseKeeper.StartProcess"/> starts a detached <c>vnr</c>.
    /// </summary>
    public Action<KeeperStart>? StartKeeper { get; init; }

    /// <summary>
    /// Gets what creates the repository history and the release store for a repository and naming; replaced in tests.
    /// By default, <see cref="CreateReleaseStores"/> builds <see cref="GitRepositoryHistory"/> and <see cref="GitReleaseStore"/>.
    /// </summary>
    public Func<ReleaseStoreSettings, (IRepositoryHistory History, IReleaseStore Store)>? ReleaseStores { get; init; }

    /// <summary>
    /// Gets the clock of prerelease labels and of the tagger time of release tags and pending markers; replaced in
    /// tests. By default, <see cref="Now"/> gives <see cref="DateTime.UtcNow"/>.
    /// </summary>
    public Func<DateTime>? UtcNow { get; init; }

    /// <summary>Gets the context of the process.</summary>
    /// <returns>The context.</returns>
    public static CommandContext ForProcess() => new()
    {
        Out = Console.Out,
        Error = Console.Error,
        Environment = System.Environment.GetEnvironmentVariable,
        WorkingDirectory = Directory.GetCurrentDirectory(),
    };

    /// <summary>Gets the current time in UTC, from <see cref="UtcNow"/> when it is set.</summary>
    /// <returns>The time.</returns>
    public DateTime Now() => this.UtcNow?.Invoke() ?? DateTime.UtcNow;

    /// <summary>Creates the repository history and the release store, through <see cref="ReleaseStores"/> when it is set.</summary>
    /// <param name="settings">The repository and the naming.</param>
    /// <returns>The history and the store.</returns>
    public (IRepositoryHistory History, IReleaseStore Store) CreateReleaseStores(ReleaseStoreSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (this.ReleaseStores != null)
        {
            return this.ReleaseStores(settings);
        }

        var history = new GitRepositoryHistory(settings.Directory);
        return (history, new GitReleaseStore(settings.Directory, settings.Naming, history, new TaggerIdentity(this.Environment, this.Now)));
    }

    /// <summary>Resolves a path against the working directory.</summary>
    /// <param name="path">The path.</param>
    /// <returns>The full path.</returns>
    public string FullPath(string path) => Path.GetFullPath(path, this.WorkingDirectory);
}
