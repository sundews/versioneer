// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VnrTests.cs" company="Sundews">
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
using TUnit.Core;
using Versioneer.Cli;
using Versioneer.Client.Commands;
using Versioneer.Development.Testing;

/// <summary>
/// <c>vnr</c> against a real server (plan §10.2): its entry point, with argument parsing, runs in-process with its own
/// working directory and environment, as a CI job would run it. Prereleases are numbered locally;
/// the lease of a stable build needs a workload identity (<see cref="VnrLeaseTests"/>, <see cref="VnrTrustTests"/>).
/// </summary>
public sealed class VnrTests
{
    private ScratchDatabase? database;
    private ServerInstance? server;
    private string? directory;
    private ScratchGit? git;

    private ServerInstance Server => this.server!;

    private string Directory => this.directory!;

    private string Url => this.Server.Client.BaseAddress!.ToString();

    [Before(Test)]
    public async Task InitializeAsync()
    {
        this.directory = System.IO.Directory.CreateTempSubdirectory("vnr-e2e-").FullName;
        if (!TestDatabase.IsConfigured())
        {
            return;
        }

        this.database = await ScratchDatabase.CreateAsync();
        try
        {
            this.server = await ServerInstance.StartAsync(this.database.ConnectionString);
        }
        catch
        {
            await this.DisposeAsync();
            throw;
        }
    }

    [After(Test)]
    public async Task DisposeAsync()
    {
        if (this.server != null)
        {
            await this.server.DisposeAsync();
            this.server = null;
        }

        if (this.database != null)
        {
            await this.database.DisposeAsync();
            this.database = null;
        }

        DeleteDirectory(this.directory);
        this.directory = null;
        DeleteDirectory(this.git == null ? null : Path.GetDirectoryName(this.git.Remote));
        this.git = null;
    }

    [Test]
    [RequiresDatabase]
    public async Task A_CI_pipeline_numbers_prereleases_without_credentials_but_needs_a_workload_identity_for_the_lease()
    {
        this.WriteConfig("""
            package: nuget/Acme.Tool
            scheme: three-part
            base: { from: Directory.Build.props }
            stages:
              production: { match: "refs/heads/(main|release/.+)" }
              development: { match: "refs/heads/feature/(?<Postfix>.+)", prerelease: "u{DateTime}-{Stage}-{Postfix}" }
            bump:
              commitMessage: { major: "=>\\s*major", minor: "=>\\s*minor" }
            write: [Directory.Build.props]
            """);
        File.WriteAllText(Path.Combine(this.Directory, "Directory.Build.props"), "<Project>\n  <PropertyGroup>\n    <Version>1.2</Version>\n  </PropertyGroup>\n</Project>\n");
        File.WriteAllText(Path.Combine(this.Directory, "Other.props"), "<Project>\n  <PropertyGroup>\n    <Version>0.0.0</Version>\n  </PropertyGroup>\n</Project>\n");
        File.WriteAllText(Path.Combine(this.Directory, "Third.props"), "<Project>\n  <PropertyGroup>\n    <Version>0.0.0</Version>\n  </PropertyGroup>\n</Project>\n");
        var git = await this.GitAsync();
        await git.CommitAsync("first");
        var githubOutput = Path.Combine(this.Directory, "github_output");
        var ci = this.CiEnvironment("refs/heads/feature/login/form", "100");

        var bump = await this.VnrAsync(ci, "conclude", "--lease", "none", "--bump-input", "Breaking change => major", "-w", "Other.props");
        var otherRef = await this.VnrAsync(ci with { RunId = "101" }, "conclude", "--lease", "none", "--ref", "refs/heads/feature/other", "-w", "Other.props");
        var feature = await this.VnrAsync(ci with { RunId = "102" }, "conclude", "--lease", "none", "-o", ">|version={Version}{NL}", ">|stable={IsStable}{NL}", "--output-file", githubOutput);
        var shortOptions = await this.VnrAsync(ci with { RunId = "104" }, "conclude", "--lease", "none", "-pp", "pre/x", "-ps", "y", "--prerelease-format", "u{DateTime}-{Prefix}-{Postfix}", "-w", "Third.props");
        var longOptions = await this.VnrAsync(ci with { RunId = "105" }, "conclude", "--lease", "none", "--prerelease-prefix", "a", "--prerelease-postfix", "b", "-w", "Third.props");
        var stable = await this.VnrAsync(WithKey(ci) with { RunId = "103", Ref = "refs/heads/main" }, "prepare");
        var anonymous = await this.VnrAsync(ci with { RunId = "103", Ref = "refs/heads/main" }, "prepare");
        var withoutLease = await this.VnrAsync(ci with { RunId = "103", Ref = "refs/heads/main" }, "conclude", "--lease", "none");

        bump.Out.Trim().Should().MatchRegex(@"^2\.0\.0-u\d{8}-\d{6}-development-login-form$", bump.Error);
        bump.Error.Should().Contain("Bump: major, from the commit message.");
        File.ReadAllText(Path.Combine(this.Directory, "Other.props")).Should().Contain($"<Version>{otherRef.Out.Trim()}</Version>", "-w replaces the configured manifests");
        otherRef.Out.Trim().Should().MatchRegex(@"^1\.2\.0-u\d{8}-\d{6}-development-other$", otherRef.Error);
        feature.Should().Be((0, string.Empty, feature.Error));
        File.ReadAllText(githubOutput).Should().MatchRegex(@"^version=1\.2\.0-u\d{8}-\d{6}-development-login-form\r?\nstable=false\r?\n$");
        File.ReadAllText(Path.Combine(this.Directory, "Directory.Build.props")).Should().MatchRegex(@"<Version>1\.2\.0-u\d{8}-\d{6}-development-login-form</Version>");
        shortOptions.Out.Trim().Should().MatchRegex(@"^1\.2\.0-u\d{8}-\d{6}-pre-x-y$", "-pp and -ps override the stage's postfix from the ref: " + shortOptions.Error);
        longOptions.Out.Trim().Should().MatchRegex(@"^1\.2\.0-u\d{8}-\d{6}-development-b$", "the stage's format has no {Prefix}: " + longOptions.Error);
        stable.Code.Should().Be(1);
        stable.Error.Should().Contain("Stage production builds a stable version of nuget/Acme.Tool").And.Contain("LeaseRequiresWorkload").And.Contain("Only a CI job's workload identity (OIDC, trusted publishing) takes a package's lease");
        anonymous.Code.Should().Be(1);
        anonymous.Error.Should().Contain("(401)").And.Contain("give the job 'permissions: id-token: write'");
        withoutLease.Code.Should().Be(1);
        withoutLease.Error.Should().Contain("production builds stable versions, which are reserved under the lease vnr prepare takes, but --lease is 'none'.");
    }

    [Test]
    [RequiresDatabase]
    public async Task A_stage_file_from_spt_stage_gives_the_stage_instead_of_the_ref()
    {
        this.WriteConfig("""
            package: nuget/Acme.Staged
            scheme: three-part
            base: "4.2"
            stages:
              production: { match: "refs/heads/main" }
              dev: { match: "refs/heads/never-matches", prerelease: "u{DateTime}-{Stage}-{Postfix}" }
            """);
        File.WriteAllText(Path.Combine(this.Directory, "production.json"), """{"schema":1,"stage":"production","versionStage":"","buildPromotion":"none","isStable":true,"prefix":"","postfix":"","feedSource":"https://api.nuget.org/v3/index.json","properties":{"Configuration":"Release"}}""");
        File.WriteAllText(Path.Combine(this.Directory, "development.json"), """{"schema":1,"stage":"development","versionStage":"dev","buildPromotion":"none","isStable":false,"prefix":"","postfix":"login/form"}""");
        var git = await this.GitAsync();
        await git.CommitAsync("first");
        var ci = this.CiEnvironment("refs/heads/feature/login/form", "400");

        var prepared = await this.VnrAsync(ci, "prepare", "--stage-file", "development.json", "-o", "{Lease} {Stage} {IsStable}");
        var prerelease = await this.VnrAsync(ci, "conclude", "--stage-file", "development.json", "--lease", "none", "--force-version", "5.0.9", "-o", "version={Version}{NL}", "stage={Stage}{NL}", "stable={IsStable}{NL}");
        var stable = await this.VnrAsync(WithKey(ci) with { RunId = "401" }, "prepare", "--stage-file", "production.json");
        var withStage = await this.VnrAsync(ci with { RunId = "402" }, "conclude", "--stage-file", "production.json", "--stage", "production", "--lease", "none");
        var missing = await this.VnrAsync(ci with { RunId = "403" }, "conclude", "--stage-file", "missing.json", "--lease", "none");

        prepared.Should().Be((0, "none dev False", prepared.Error));
        prerelease.Code.Should().Be(0, prerelease.Error);
        prerelease.Out.Should().MatchRegex(@"^version=4\.2\.0-u\d{8}-\d{6}-dev-login-form\r?\nstage=dev\r?\nstable=false\r?\n$", "the ref would match no stage");
        prerelease.Error.Should().Contain("the forced version is ignored", "a prerelease stage ignores the forced version, which CI passes to every run");
        stable.Code.Should().Be(1);
        stable.Error.Should().Contain("Stage production builds a stable version").And.Contain("LeaseRequiresWorkload", "the stage file makes the build stable, though the ref matches no stage");
        withStage.Should().Be((1, string.Empty, $"vnr: --stage-file can't be combined with --stage: the stage file already holds the stage spt matched. Give either --stage-file, or --ref and --stage.{Environment.NewLine}"));
        missing.Should().Be((1, string.Empty, $"vnr: The stage file 'missing.json' doesn't exist. spt stage writes it with --stage-file <path>.{Environment.NewLine}"));
    }

    [Test]
    [RequiresDatabase]
    public async Task Mistakes_are_explained_before_and_by_the_server()
    {
        var git = await this.GitAsync();
        await git.CommitAsync("first");
        var ci = this.CiEnvironment("refs/heads/main", "300");
        var server = new[] { "--server", this.Url };
        string[] calendar = ["conclude", "--lease", "none", "-p", "nuget/Acme.Cal", "--scheme", "calendar:YYYY.MM.N", "--stage", "nightly", "--prerelease-format", "n{DateTime}", .. server];

        var first = await this.VnrAsync(ci, calendar);
        var calendarBump = await this.VnrAsync(ci with { RunId = "301" }, [.. calendar, "--bump", "major"]);
        var noStage = await this.VnrAsync(ci, ["conclude", "--lease", "none", "-p", "nuget/Acme.Cal", .. server]);
        var badKey = await this.VnrAsync(WithKey(ci) with { KeyId = "unknown" }, ["prepare", "-p", "nuget/Acme.Cal", "--stage", "production", .. server]);
        var unreachable = await this.VnrAsync(new Ci(null, null, null), ["account", "list", "--server", "http://127.0.0.1:9", "--timeout", "2"]);
        var tooManyValues = await this.VnrAsync(ci, ["trust", "remove", "release", "4.5.6", "--account", "acme", .. server]);
        var removedNext = await this.VnrAsync(ci, ["next", "-p", "nuget/Acme.Cal", .. server]);
        var removedRecord = await this.VnrAsync(ci, ["record", "1.2.3", "-p", "nuget/Acme.Cal", .. server]);
        var removedLatest = await this.VnrAsync(ci, ["latest", "-p", "nuget/Acme.Cal", .. server]);
        var removedStatus = await this.VnrAsync(ci, ["status", "1.2.3", "-p", "nuget/Acme.Cal", .. server]);
        var removedImport = await this.VnrAsync(ci, ["import", "-p", "nuget/Acme.Cal", "--from", "nuget-v3", .. server]);
        var removedFeeds = await this.VnrAsync(ci, ["feeds", "list", "-p", "nuget/Acme.Cal", .. server]);
        var removedFeedCredentials = await this.VnrAsync(ci, ["feed-credentials", "list", .. server]);
        var removedDeployKey = await this.VnrAsync(ci, ["deploy-key", "generate", "--out", "ci"]);

        first.Code.Should().Be(0, first.Error);
        first.Out.Trim().Should().MatchRegex(@"^\d{4}\.\d{1,2}\.0-n\d{8}-\d{6}$");
        calendarBump.Should().Be((1, string.Empty, calendarBump.Error));
        calendarBump.Error.Should().Contain("has no bumps: the line moves with the date");
        noStage.Error.Should().Contain("No stages");
        badKey.Error.Should().Contain("refused the key 'unknown'");
        unreachable.Should().Be((1, string.Empty, unreachable.Error));
        unreachable.Error.Should().Contain("couldn't be reached");
        tooManyValues.Should().Be((1, string.Empty, tooManyValues.Error));
        tooManyValues.Error.Should().Contain("4.5.6");
        foreach (var removed in new[] { removedNext, removedRecord, removedLatest, removedStatus, removedImport, removedFeeds, removedFeedCredentials, removedDeployKey })
        {
            removed.Code.Should().Be(1, "vnr next, record, latest, status and import (ADR 0024) and vnr feeds, feed-credentials and deploy-key (ADR 0025) were removed");
            (removed.Out + removed.Error).Should().Contain("an unknown verb was used").And.NotContain("No stages");
        }
    }

    [Test]
    public async Task Key_generate_writes_a_key_pair_and_overwrites_one_only_with_force()
    {
        var generated = await this.VnrAsync(new Ci(null, null, null), "key", "generate", "--out", "admin");
        var privateKey = File.ReadAllText(Path.Combine(this.Directory, "admin.pem"));
        var again = await this.VnrAsync(new Ci(null, null, null), "key", "generate", "--out", "admin");
        var kept = File.ReadAllText(Path.Combine(this.Directory, "admin.pem"));
        var forced = await this.VnrAsync(new Ci(null, null, null), "key", "generate", "--out", "admin", "--force");
        var withoutSubCommand = await this.VnrAsync(new Ci(null, null, null), "key");

        generated.Should().Be((0, string.Empty, generated.Error));
        generated.Error.Should().Contain("Versioneer:Admin:PublicKey on the server to the contents of admin.pub").And.Contain("Versioneer:Auth:SigningKey on the server to the contents of admin.pem");
        privateKey.Should().StartWith("-----BEGIN PRIVATE KEY-----");
        File.ReadAllText(Path.Combine(this.Directory, "admin.pub")).Should().StartWith("-----BEGIN PUBLIC KEY-----");
        again.Should().Be((1, string.Empty, $"vnr: admin.pem or admin.pub exists already. Use --force to overwrite.{Environment.NewLine}"));
        kept.Should().Be(privateKey);
        forced.Code.Should().Be(0, forced.Error);
        File.ReadAllText(Path.Combine(this.Directory, "admin.pem")).Should().NotBe(privateKey);
        withoutSubCommand.Code.Should().Be(1);
        withoutSubCommand.Error.Should().Contain("key needs a sub-command: generate.");
    }

    [Test]
    [Arguments("prepare")]
    [Arguments("conclude", "--lease", "none")]
    [Arguments("lease", "keep", "nuget/Acme.Tool", "0197a4a5-0000-7000-8000-000000000000", "--until", "2026-12-20")]
    public async Task The_verbs_of_a_build_have_no_key_options(params string[] verb)
    {
        var withKey = await this.VnrAsync(new Ci(null, null, null), [.. verb, "--key-id", "admin", "--private-key", "admin.pem"]);

        withKey.Code.Should().Be(1);
        (withKey.Out + withKey.Error).Should().Contain("--key-id", "a key can't take a package's lease");
    }

    private static void DeleteDirectory(string? path)
    {
        if (path == null)
        {
            return;
        }

        // git makes its object files read-only.
        foreach (var file in System.IO.Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        System.IO.Directory.Delete(path, true);
    }

    /// <summary>The job with the admin's key: <c>prepare</c> and <c>conclude</c> take a key from the environment only.</summary>
    private static Ci WithKey(Ci ci) => ci with { KeyId = "admin", PrivateKey = TestKeys.Admin.ExportPkcs8PrivateKeyPem() };

    private Ci CiEnvironment(string gitRef, string runId) => new(null, gitRef, runId) { Server = this.Url };

    private async Task<ScratchGit> GitAsync() =>
        this.git ??= await ScratchGit.CreateAsync(this.Directory, System.IO.Directory.CreateTempSubdirectory("vnr-e2e-remote-").FullName);

    private void WriteConfig(string yaml) =>
        File.WriteAllText(Path.Combine(this.Directory, "versioneer.yml"), $"server: {this.Url}\n{yaml}");

    private async Task<(int Code, string Out, string Error)> VnrAsync(Ci ci, params string[] args)
    {
        var environment = new Dictionary<string, string?>
        {
            ["VERSIONEER_KEY_ID"] = ci.KeyId,
            ["VERSIONEER_PRIVATE_KEY"] = ci.PrivateKey,
            ["VERSIONEER_SERVER"] = ci.Server,
        };
        if (ci.RunId != null)
        {
            environment["GITHUB_ACTIONS"] = "true";
            environment["GITHUB_REF"] = ci.Ref;
            environment["GITHUB_RUN_ID"] = ci.RunId;
        }

        using var output = new StringWriter();
        using var error = new StringWriter();
        var context = new CommandContext
        {
            Out = output,
            Error = error,
            Environment = name => environment.GetValueOrDefault(name),
            WorkingDirectory = ci.WorkingDirectory ?? this.Directory,
            Delay = (_, _) => Task.CompletedTask,
            StartKeeper = _ => { },
            ReleaseStores = this.git?.ReleaseStores(name => environment.GetValueOrDefault(name)),
        };
        var code = await Program.RunAsync(args, context, CancellationToken.None);
        return (code, output.ToString(), error.ToString());
    }

    /// <summary>A CI job's environment.</summary>
    private sealed record Ci(string? KeyId, string? Ref, string? RunId)
    {
        public string? PrivateKey { get; init; }

        public string? Server { get; init; }

        public string? WorkingDirectory { get; init; }
    }
}
