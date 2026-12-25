// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VnrKeeperProcessTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Client.Commands;

/// <summary>
/// How <c>vnr prepare</c> starts the lease keeper (ADR 0022), with the real <c>vnr</c>: detached, with the keeper's
/// variables, and holding none of the step's handles. A CI runner reads the step's output until every writer closed
/// it, so a keeper that inherited it (any inheritable handle is inherited on Windows) would keep the prepare step
/// running until the keeper ends. The keeper renews against a server that can't be reached, so it keeps running. The
/// tests run alone: a process another test starts meanwhile would inherit the test's pipe on Windows and hold it open.
/// </summary>
[NotInParallel]
public sealed class VnrKeeperProcessTests : IDisposable
{
    private const string Unreachable = "http://127.0.0.1:9/";
    private static readonly TimeSpan PipeWait = TimeSpan.FromSeconds(10);
    private readonly string directory = Directory.CreateTempSubdirectory("vnr-keeper-").FullName;

    private static string Vnr => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "vnr.exe" : "vnr");

    public void Dispose()
    {
        try
        {
            Directory.Delete(this.directory, true);
        }
        catch (IOException)
        {
            // A keeper that was just killed may still hold its log; the temporary folder is cleaned up eventually.
        }
    }

    [Test]
    public async Task The_detached_keeper_runs_with_its_variables_and_holds_none_of_the_steps_handles()
    {
        var log = Path.Combine(this.directory, "keeper.log");
        using var pipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);

        using var keeper = LeaseKeeper.StartDetached(Vnr, Keep(log), new Dictionary<string, string> { ["VERSIONEER_SERVER"] = Unreachable }, this.directory);
        try
        {
            pipe.DisposeLocalCopyOfClientHandle();
            var read = await pipe.ReadAsync(new byte[16]).AsTask().WaitAsync(PipeWait);
            await WaitForAsync(() => ReadOrEmpty(log).Contains($"renewing failed: {Unreachable}", StringComparison.Ordinal));

            read.Should().Be(0, "the pipe ends when the step's own handle is closed, while the keeper still runs");
            keeper.HasExited.Should().BeFalse("the keeper keeps renewing until the lease ends");
            ReadOrEmpty(log).Should().Contain("Keeping the lease");
        }
        finally
        {
            keeper.Kill();
            await keeper.WaitForExitAsync();
        }
    }

    [Test]
    public async Task On_Windows_a_keeper_started_as_before_held_the_steps_handles()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // The control: Process.Start with the standard streams redirected and closed, as the keeper was started before.
        using var pipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var start = new ProcessStartInfo(Vnr)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = this.directory,
        };
        foreach (var argument in Keep(Path.Combine(this.directory, "control.log")))
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["VERSIONEER_SERVER"] = Unreachable;
        using var keeper = Process.Start(start)!;
        try
        {
            keeper.StandardInput.Close();
            keeper.StandardOutput.Close();
            keeper.StandardError.Close();
            pipe.DisposeLocalCopyOfClientHandle();
            var read = () => pipe.ReadAsync(new byte[16]).AsTask().WaitAsync(TimeSpan.FromSeconds(3));

            await read.Should().ThrowAsync<TimeoutException>("the keeper inherited the pipe and holds it while it runs");
        }
        finally
        {
            keeper.Kill();
            await keeper.WaitForExitAsync();
        }
    }

    private static string ReadOrEmpty(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        // A busy CI runner can take many seconds to start the process.
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(60) && !condition())
        {
            await Task.Delay(20);
        }

        condition().Should().BeTrue();
    }

    private static string[] Keep(string log) =>
        ["lease", "keep", "nuget/Acme.Tool", Guid.NewGuid().ToString(), "--until", DateTime.UtcNow.AddMinutes(5).ToString("O"), "--log", log, "--timeout", "1"];
}
