// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Processes.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Runs;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>Runs other programs: git, and the CI agents that hand out OIDC tokens.</summary>
internal static class Processes
{
    /// <summary>
    /// How long a program may finish after a cancellation before it is killed. A push that is on its way then lands
    /// before the lease is released, and git removes its lock files. GitHub kills a cancelled step after 10 seconds.
    /// </summary>
    internal static readonly TimeSpan CancellationGrace = TimeSpan.FromSeconds(5);

    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>Runs a program and returns its output.</summary>
    /// <param name="fileName">The program.</param>
    /// <param name="workingDirectory">The folder to run in.</param>
    /// <param name="environment">Environment variables to set, or <c>null</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="arguments">The arguments.</param>
    /// <returns>The exit code, standard output and standard error; exit code -1 when the program can't be started.</returns>
    public static Task<(int ExitCode, string Output, string Error)> RunAsync(
        string fileName,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken,
        params string[] arguments) =>
        RunAsync(fileName, workingDirectory, environment, null, false, arguments, cancellationToken);

    /// <summary>
    /// Runs a program with text on its standard input, in UTF-8 without a byte order mark for standard input, output
    /// and error, and returns its output. The input is written as given (so <c>\n</c> stays <c>\n</c>), then standard
    /// input is closed.
    /// </summary>
    /// <param name="fileName">The program.</param>
    /// <param name="workingDirectory">The folder to run in.</param>
    /// <param name="environment">Environment variables to set, or <c>null</c>.</param>
    /// <param name="standardInput">The text for standard input, or <c>null</c> to close it at once.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="arguments">The arguments.</param>
    /// <returns>The exit code, standard output and standard error; exit code -1 when the program can't be started.</returns>
    public static Task<(int ExitCode, string Output, string Error)> RunAsync(
        string fileName,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        string? standardInput,
        CancellationToken cancellationToken,
        params string[] arguments) =>
        RunAsync(fileName, workingDirectory, environment, standardInput, true, arguments, cancellationToken);

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(
        string fileName,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        string? standardInput,
        bool utf8,
        string[] arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = utf8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (utf8)
        {
            startInfo.StandardInputEncoding = Utf8;
            startInfo.StandardOutputEncoding = Utf8;
            startInfo.StandardErrorEncoding = Utf8;
        }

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

            // Read on after a cancellation too, so a program that is finishing doesn't block on a full pipe.
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                if (utf8)
                {
                    await WriteInputAsync(process, standardInput, cancellationToken).ConfigureAwait(false);
                }

                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                return (process.ExitCode, await output.WaitAsync(cancellationToken).ConfigureAwait(false), await error.WaitAsync(cancellationToken).ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                await StopAsync(process).ConfigureAwait(false);
                throw;
            }
        }
        catch (Win32Exception exception)
        {
            return (-1, string.Empty, $"{fileName} couldn't be started: {exception.Message}");
        }
    }

    private static async Task WriteInputAsync(Process process, string? standardInput, CancellationToken cancellationToken)
    {
        try
        {
            if (standardInput != null)
            {
                await process.StandardInput.WriteAsync(standardInput.AsMemory(), cancellationToken).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
            // The program ended without reading all of its input; its exit code and error say why.
        }
        finally
        {
            process.StandardInput.Close();
        }
    }

    /// <summary>Lets a program finish after a cancellation, and kills it with its children after <see cref="CancellationGrace"/>.</summary>
    private static async Task StopAsync(Process process)
    {
        using var grace = new CancellationTokenSource(CancellationGrace);
        try
        {
            await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or AggregateException)
            {
                // It ended just now, or a child can't be killed; there is nothing more to do.
            }
        }
    }
}
