// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Processes.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Runs;

using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

/// <summary>Runs other programs: git, and the CI agents that hand out OIDC tokens.</summary>
internal static class Processes
{
    /// <summary>Runs a program and returns its output.</summary>
    /// <param name="fileName">The program.</param>
    /// <param name="workingDirectory">The folder to run in.</param>
    /// <param name="environment">Environment variables to set, or <c>null</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="arguments">The arguments.</param>
    /// <returns>The exit code, standard output and standard error; exit code -1 when the program can't be started.</returns>
    public static async Task<(int ExitCode, string Output, string Error)> RunAsync(
        string fileName,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken,
        params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            startInfo.Environment[name] = value;
        }

        try
        {
            using var process = Process.Start(startInfo)!;
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (Win32Exception exception)
        {
            return (-1, string.Empty, $"{fileName} couldn't be started: {exception.Message}");
        }
    }
}
