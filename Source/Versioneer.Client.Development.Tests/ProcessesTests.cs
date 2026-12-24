// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ProcessesTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Client.Runs;

/// <summary>
/// The standard input overload of <see cref="Processes"/>: UTF-8 without a byte order mark both ways, <c>\n</c> kept
/// as it is, and standard input closed, so <c>git mktag</c> and <c>for-each-ref %(contents)</c> see the trailers as written.
/// </summary>
public sealed class ProcessesTests
{
    private const string Text = "Versioneer-Stage: prodæøå ✓\n";

    private string? directory;
    private long cancelled;

    private string Directory => this.directory!;

    [Before(Test)]
    public void CreateDirectory() => this.directory = System.IO.Directory.CreateTempSubdirectory("vnr-processes-").FullName;

    [After(Test)]
    public void DeleteDirectory()
    {
        if (this.directory != null)
        {
            foreach (var file in System.IO.Directory.EnumerateFiles(this.directory, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            System.IO.Directory.Delete(this.directory, true);
            this.directory = null;
        }
    }

    [Test]
    public async Task Standard_input_is_written_as_UTF8_without_BOM_and_with_LF_and_then_closed()
    {
        var bytes = Encoding.UTF8.GetBytes(Text);
        var header = Encoding.ASCII.GetBytes($"blob {bytes.Length}\0");
#pragma warning disable CA5350 // git names objects by SHA-1.
        var expected = Convert.ToHexStringLower(SHA1.HashData([.. header, .. bytes]));
#pragma warning restore CA5350

        var (exitCode, output, error) = await Processes.RunAsync("git", this.Directory, this.Environment(), Text, CancellationToken.None, "hash-object", "--stdin");

        exitCode.Should().Be(0, error);
        output.Trim().Should().Be(expected);
    }

    [Test]
    public async Task Standard_output_is_read_as_UTF8()
    {
        (await Processes.RunAsync("git", this.Directory, this.Environment(), null, CancellationToken.None, "init", "-q")).ExitCode.Should().Be(0);
        var (_, oid, _) = await Processes.RunAsync("git", this.Directory, this.Environment(), Text, CancellationToken.None, "hash-object", "-w", "--stdin");

        var (exitCode, output, error) = await Processes.RunAsync("git", this.Directory, this.Environment(), null, CancellationToken.None, "cat-file", "blob", oid.Trim());

        exitCode.Should().Be(0, error);
        output.Should().Be(Text);
    }

    [Test]
    public async Task A_program_that_cannot_be_started_gives_exit_code_minus_1()
    {
        var (exitCode, _, error) = await Processes.RunAsync("vnr-no-such-program", this.Directory, null, "input", CancellationToken.None);

        exitCode.Should().Be(-1);
        error.Should().Contain("couldn't be started");
    }

    [Test]
    public async Task A_cancelled_program_may_finish_first()
    {
        // As a push on its way: the lease is released after it, not before.
        using var cancellation = new CancellationTokenSource();

        var act = () => this.RunShellAsync("touch started; sleep 1; touch finished", cancellation);

        await act.Should().ThrowAsync<OperationCanceledException>();
        File.Exists(Path.Combine(this.Directory, "finished")).Should().BeTrue();
    }

    [Test]
    public async Task A_cancelled_program_that_does_not_finish_is_stopped_with_its_children()
    {
        using var cancellation = new CancellationTokenSource();

        var act = () => this.RunShellAsync("touch started; sleep 15; touch finished", cancellation);

        await act.Should().ThrowAsync<OperationCanceledException>();
        Stopwatch.GetElapsedTime(this.cancelled).Should().BeGreaterThan(Processes.CancellationGrace - TimeSpan.FromSeconds(1)).And.BeLessThan(TimeSpan.FromSeconds(14));
        await Task.Delay(TimeSpan.FromSeconds(16) - Stopwatch.GetElapsedTime(this.cancelled));
        File.Exists(Path.Combine(this.Directory, "finished")).Should().BeFalse();
    }

    /// <summary>Runs a command in git's shell, which every system with git has, and cancels it once it has started.</summary>
    private async Task RunShellAsync(string command, CancellationTokenSource cancellation)
    {
        var run = Processes.RunAsync("git", this.Directory, this.Environment(), cancellation.Token, "-c", $"alias.vnr-test=!{command}", "vnr-test");
        while (!File.Exists(Path.Combine(this.Directory, "started")) && !run.IsCompleted)
        {
            await Task.Delay(20);
        }

        this.cancelled = Stopwatch.GetTimestamp();
        await cancellation.CancelAsync();
        await run;
    }

    private Dictionary<string, string> Environment()
    {
        var global = Path.Combine(this.Directory, "empty.gitconfig");
        File.WriteAllText(global, string.Empty);
        return new Dictionary<string, string>(StringComparer.Ordinal) { ["GIT_CONFIG_NOSYSTEM"] = "1", ["GIT_CONFIG_GLOBAL"] = global };
    }
}
