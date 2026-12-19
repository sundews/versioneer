// --------------------------------------------------------------------------------------------------------------------
// <copyright file="GitTagImportTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Client.Api;
using Versioneer.Client.Import;
using Versioneer.Client.Runs;

/// <summary><c>vnr import --from git</c> reads the commit each tag points to (ADR 0021).</summary>
public sealed class GitTagImportTests : IDisposable
{
    private readonly string repository = Path.Combine(Path.GetTempPath(), "vnr-git-tags-" + Guid.NewGuid().ToString("N"));

    public GitTagImportTests()
    {
        Directory.CreateDirectory(this.repository);
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(this.repository, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(this.repository, true);
    }

    [Test]
    public async Task Lightweight_and_annotated_tags_carry_the_commit_they_point_to()
    {
        await this.GitAsync("init", "-q");
        await this.GitAsync("commit", "-q", "--allow-empty", "-m", "first");
        var first = await this.GitAsync("rev-parse", "HEAD");
        await this.GitAsync("tag", "v1.0.0");
        await this.GitAsync("commit", "-q", "--allow-empty", "-m", "second");
        var second = await this.GitAsync("rev-parse", "HEAD");
        await this.GitAsync("tag", "-a", "v1.1.0", "-m", "release 1.1.0");
        await this.GitAsync("tag", "other");

        var list = await ImportSources.ReadGitTagsAsync(this.repository, this.repository, "v{Version}", CancellationToken.None);

        list.Versions.Should().BeEquivalentTo([new ImportedVersion("1.0.0", Commit: first), new ImportedVersion("1.1.0", Commit: second)]);
        list.Ignored.Should().Equal("other");
    }

    private async Task<string> GitAsync(params string[] arguments)
    {
        // A scratch repository: its own identity, and no signing that the machine's configuration might ask for.
        var (exitCode, output, error) = await Git.RunAsync(
            this.repository,
            CancellationToken.None,
            ["-c", "user.name=vnr", "-c", "user.email=vnr@example.com", "-c", "commit.gpgsign=false", "-c", "tag.gpgsign=false", .. arguments]);
        exitCode.Should().Be(0, error);
        return output.Trim();
    }
}
