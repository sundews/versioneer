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

    /// <summary>Gets the context of the process.</summary>
    /// <returns>The context.</returns>
    public static CommandContext ForProcess() => new()
    {
        Out = Console.Out,
        Error = Console.Error,
        Environment = System.Environment.GetEnvironmentVariable,
        WorkingDirectory = Directory.GetCurrentDirectory(),
    };

    /// <summary>Resolves a path against the working directory.</summary>
    /// <param name="path">The path.</param>
    /// <returns>The full path.</returns>
    public string FullPath(string path) => Path.GetFullPath(path, this.WorkingDirectory);
}
