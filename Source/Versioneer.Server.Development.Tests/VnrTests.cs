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
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Cli;
using Versioneer.Client.Commands;
using Versioneer.Client.Runs;
using Versioneer.Development.Testing;

/// <summary>
/// <c>vnr</c> against a real server (plan §10.2): its entry point, with argument parsing, runs in-process with its own
/// working directory and environment, as a CI job would run it.
/// </summary>
public sealed class VnrTests
{
    private ScratchDatabase? database;
    private ServerInstance? server;
    private string? directory;

    private ServerInstance Server => this.server!;

    private string Directory => this.directory!;

    private string Url => this.Server.Client.BaseAddress!.ToString();

    [Before(Test)]
    public async Task InitializeAsync()
    {
        this.directory = System.IO.Directory.CreateTempSubdirectory("vnr-e2e-").FullName;
        if (TestDatabase.AdminConnectionString == null)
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

        if (this.directory != null)
        {
            // git makes its object files read-only.
            foreach (var file in System.IO.Directory.EnumerateFiles(this.directory, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            System.IO.Directory.Delete(this.directory, true);
            this.directory = null;
        }
    }

    [Test]
    [RequiresPostgres]
    public async Task A_CI_pipeline_gets_versions_with_a_deploy_key_from_vnr()
    {
        var keyId = await this.SetUpDeployKeyAsync("nuget/Acme*");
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
        var githubOutput = Path.Combine(this.Directory, "github_output");
        var ci = this.CiEnvironment(keyId, "refs/heads/main", "100");

        var first = await this.VnrAsync(ci, "next", "-o", ">|version={Version}{NL}", ">|stable={IsStable}{NL}", "--output-file", githubOutput);
        var rerun = await this.VnrAsync(ci, "next");
        var secondRun = await this.VnrAsync(ci with { RunId = "101" }, "next");
        var bump = await this.VnrAsync(ci with { RunId = "102" }, "next", "--bump-input", "Breaking change => major");
        var feature = await this.VnrAsync(ci with { RunId = "103", Ref = "refs/heads/feature/login/form" }, "next");
        var latest = await this.VnrAsync(ci, "latest");

        first.Should().Be((0, string.Empty, first.Error));
        File.ReadAllText(githubOutput).Should().Be($"version=1.2.0{Environment.NewLine}stable=true{Environment.NewLine}");
        first.Error.Should().Contain("nuget/Acme.Tool 1.2.0 (production, line 1.2, three-part, allocated, current line now 1.2)");
        rerun.Out.Trim().Should().Be("1.2.0", rerun.Error);
        rerun.Error.Should().Contain("reused by this run");
        secondRun.Out.Trim().Should().Be("1.2.1", secondRun.Error);
        bump.Out.Trim().Should().Be("2.0.0", bump.Error);
        bump.Error.Should().Contain("Bump: major, from the commit message.").And.Contain("current line now 2.0");
        feature.Out.Trim().Should().MatchRegex(@"^2\.0\.1-u\d{8}-\d{6}-development-login-form$");
        File.ReadAllText(Path.Combine(this.Directory, "Directory.Build.props")).Should().Contain($"<Version>{feature.Out.Trim()}</Version>");
        latest.Should().Be((0, $"2.0.0{Environment.NewLine}", string.Empty));
    }

    [Test]
    [RequiresPostgres]
    public async Task A_stage_file_from_spt_stage_gives_the_stage_instead_of_the_ref()
    {
        var keyId = await this.SetUpDeployKeyAsync("nuget/Acme*");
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
        var ci = this.CiEnvironment(keyId, "refs/heads/feature/login/form", "400");

        var stable = await this.VnrAsync(ci, "next", "--stage-file", "production.json", "-o", "version={Version}{NL}", "stage={Stage}{NL}", "stable={IsStable}{NL}");
        var prerelease = await this.VnrAsync(ci with { RunId = "401" }, "next", "--stage-file", "development.json");
        var withStage = await this.VnrAsync(ci with { RunId = "402" }, "next", "--stage-file", "production.json", "--stage", "production");
        var missing = await this.VnrAsync(ci with { RunId = "403" }, "next", "--stage-file", "missing.json");

        stable.Code.Should().Be(0, stable.Error);
        stable.Out.Should().Be($"version=4.2.0{Environment.NewLine}stage=production{Environment.NewLine}stable=true{Environment.NewLine}", "the ref would match no stage");
        prerelease.Code.Should().Be(0, prerelease.Error);
        prerelease.Out.Trim().Should().MatchRegex(@"^4\.2\.1-u\d{8}-\d{6}-dev-login-form$");
        withStage.Should().Be((1, string.Empty, $"vnr: --stage-file can't be combined with --stage: the stage file already holds the stage spt matched.{Environment.NewLine}"));
        missing.Should().Be((1, string.Empty, $"vnr: The stage file 'missing.json' doesn't exist. spt stage writes it with --stage-file <path>.{Environment.NewLine}"));
    }

    [Test]
    [RequiresPostgres]
    public async Task A_forced_version_is_recorded_like_vnr_record_and_fails_when_it_is_taken()
    {
        var keyId = await this.SetUpDeployKeyAsync("nuget/Acme*");
        this.WriteConfig("""
            package: nuget/Acme.Forced
            scheme: three-part
            base: "5.0"
            stages:
              production: { match: "refs/heads/main" }
              dev: { prerelease: "u{DateTime}-{Stage}-{Postfix}" }
            """);
        File.WriteAllText(Path.Combine(this.Directory, "production.json"), """{"schema":1,"stage":"production","versionStage":"","buildPromotion":"none","isStable":true,"prefix":"","postfix":""}""");
        File.WriteAllText(Path.Combine(this.Directory, "development.json"), """{"schema":1,"stage":"development","versionStage":"dev","buildPromotion":"none","isStable":false,"prefix":"","postfix":"login"}""");
        var ci = this.CiEnvironment(keyId, "refs/heads/main", "500");

        var first = await this.VnrAsync(ci, "next", "--stage-file", "production.json");
        var forced = await this.VnrAsync(ci with { RunId = "501" }, "next", "--stage-file", "production.json", "--force-version", "5.0.7", "--bump", "minor", "-o", "version={Version}{NL}", "stage={Stage}{NL}");
        var rerun = await this.VnrAsync(ci with { RunId = "501" }, "next", "--stage-file", "production.json", "--force-version", "5.0.7");
        var taken = await this.VnrAsync(ci with { RunId = "502" }, "next", "--stage-file", "production.json", "--force-version", "5.0.7");
        var blank = await this.VnrAsync(ci with { RunId = "503" }, "next", "--stage-file", "production.json", "--force-version", "\"\"");
        var prerelease = await this.VnrAsync(ci with { RunId = "504" }, "next", "--stage-file", "production.json", "--force-version", "5.1.0-beta");
        var feature = await this.VnrAsync(ci with { RunId = "505" }, "next", "--stage-file", "development.json", "--force-version", "5.0.9");
        var quoted = await this.VnrAsync(ci with { RunId = "506" }, "next", "--stage-file", "production.json", "--force-version", "''");

        first.Out.Trim().Should().Be("5.0.0");
        forced.Code.Should().Be(0, forced.Error);
        forced.Out.Should().Be($"version=5.0.7{Environment.NewLine}stage=production{Environment.NewLine}", "a forced version takes no bump");
        forced.Error.Should().Contain("--bump ignored");
        rerun.Code.Should().Be(0, rerun.Error);
        rerun.Out.Trim().Should().Be("5.0.7", "a re-run of the run that recorded it gets it back");
        taken.Code.Should().Be(1);
        taken.Error.Should().Contain("5.0.7 already exists");
        blank.Code.Should().Be(0, blank.Error);
        blank.Out.Trim().Should().Be("5.0.8", "a blank forced version is none, and the counter counted 5.0.7");
        prerelease.Code.Should().Be(1);
        prerelease.Error.Should().Contain("Only stable versions are recorded");
        feature.Code.Should().Be(0, feature.Error);
        feature.Out.Trim().Should().MatchRegex(@"^5\.0\.9-u\d{8}-\d{6}-dev-login$", "a prerelease stage ignores the forced version, which CI passes to every run");
        feature.Error.Should().Contain("the forced version is ignored");
        quoted.Code.Should().Be(0, quoted.Error);
        quoted.Out.Trim().Should().Be("5.0.9", "'' is blank too");
    }

    [Test]
    [RequiresPostgres]
    public async Task Recorded_versions_count_and_status_shows_the_history()
    {
        var keyId = await this.SetUpDeployKeyAsync("nuget/Acme*");
        var ci = this.CiEnvironment(keyId, "refs/heads/main", "200");
        var server = new[] { "--server", this.Url };

        var first = await this.VnrAsync(ci, ["next", "-p", "nuget/Acme.Lib", "--stage", "production", "--base", "3.1", .. server]);
        var record = await this.VnrAsync(ci with { RunId = "201" }, ["record", "3.1.7", "-p", "nuget/Acme.Lib", "--stage", "hotfix", .. server]);
        var next = await this.VnrAsync(ci with { RunId = "202" }, ["next", "-p", "nuget/Acme.Lib", "--stage", "production", .. server]);
        var status = await this.VnrAsync(ci, ["status", "3.1.7", "-p", "nuget/Acme.Lib", .. server]);
        var package = await this.VnrAsync(ci, ["status", "-p", "nuget/Acme.Lib", .. server]);
        var unknown = await this.VnrAsync(ci, ["status", "-p", "nuget/Acme.Lib", .. server, "9.9.9"]);
        var token = await this.VnrAsync(ci, ["token", .. server]);

        first.Out.Trim().Should().Be("3.1.0");
        record.Out.Trim().Should().Be("3.1.7");
        next.Out.Trim().Should().Be("3.1.8");
        status.Out.Should().StartWith("nuget/Acme.Lib 3.1.7: allocated").And.Contain("for hotfix in line 3.1");
        package.Out.Should().Contain("scheme: three-part, bumps: minor, major").And.Contain("current line: 3.1").And.Contain("3.1.8");
        unknown.Code.Should().Be(VersionCommands.NotFound);
        token.Out.Trim().Split('.').Should().HaveCount(3);
    }

    [Test]
    [RequiresPostgres]
    public async Task Import_reads_a_version_list_and_a_dry_run_sends_nothing()
    {
        await this.SetUpDeployKeyAsync("nuget/Acme*");
        File.WriteAllText(Path.Combine(this.Directory, "versions.txt"), "1.0.0\n1.0.1\n1.1.0\nnot-a-version\n");
        var admin = this.AdminArguments();

        var dryRun = await this.VnrAsync(new Ci(null, null, null), ["import", "-p", "nuget/Acme.Old", "--from", "file:versions.txt", "--dry-run", .. admin]);
        var import = await this.VnrAsync(new Ci(null, null, null), ["import", "-p", "nuget/Acme.Old", "--from", "file:versions.txt", .. admin]);
        var again = await this.VnrAsync(new Ci(null, null, null), ["import", "-p", "nuget/Acme.Old", "--from", "file:versions.txt", .. admin]);

        dryRun.Out.Should().Be(string.Join(string.Empty, "1.0.0", Environment.NewLine, "1.0.1", Environment.NewLine, "1.1.0", Environment.NewLine, "not-a-version", Environment.NewLine));
        dryRun.Error.Should().Contain("nothing was sent");
        import.Code.Should().Be(0, import.Error);
        import.Out.Should().Contain("imported 3, already known 0, skipped 1").And.Contain("skipped not-a-version: InvalidVersion").And.Contain("Suggested scheme: three-part");
        again.Out.Should().Contain("imported 0, already known 3");
    }

    [Test]
    [RequiresPostgres]
    public async Task Mistakes_are_explained_before_and_by_the_server()
    {
        var keyId = await this.SetUpDeployKeyAsync("nuget/Acme*");
        var ci = this.CiEnvironment(keyId, "refs/heads/main", "300");
        var server = new[] { "--server", this.Url };

        var first = await this.VnrAsync(ci, ["next", "-p", "nuget/Acme.Cal", "--scheme", "calendar:YYYY.MM.N", "--stage", "production", .. server]);
        var calendarBump = await this.VnrAsync(ci with { RunId = "301" }, ["next", "-p", "nuget/Acme.Cal", "--scheme", "calendar:YYYY.MM.N", "--stage", "production", "--bump", "major", .. server]);
        var mismatch = await this.VnrAsync(ci with { RunId = "302" }, ["next", "-p", "nuget/Acme.Cal", "--scheme", "three-part", "--base", "1.0", "--stage", "production", .. server]);
        var notClaimed = await this.VnrAsync(ci with { RunId = "303" }, ["next", "-p", "nuget/Other.Tool", "--base", "1.0", "--stage", "production", .. server]);
        var noStage = await this.VnrAsync(ci, ["next", "-p", "nuget/Acme.Cal", .. server]);
        var badKey = await this.VnrAsync(ci with { KeyId = "dk_unknown" }, ["next", "-p", "nuget/Acme.Cal", "--stage", "production", .. server]);
        var unreachable = await this.VnrAsync(new Ci(null, null, null), ["latest", "-p", "nuget/Acme.Cal", "--server", "http://127.0.0.1:9", "--timeout", "2"]);
        var tooManyValues = await this.VnrAsync(ci, ["record", "1.2.3", "-p", "nuget/Acme.Cal", "4.5.6", .. server]);

        first.Code.Should().Be(0, first.Error);
        first.Out.Trim().Should().MatchRegex(@"^\d{4}\.\d{1,2}\.0$");
        calendarBump.Should().Be((1, string.Empty, calendarBump.Error));
        calendarBump.Error.Should().Contain("has no bumps: the line moves with the date");
        mismatch.Error.Should().Contain("SchemeMismatch (409)");
        notClaimed.Error.Should().Contain("(403)");
        noStage.Error.Should().Contain("No stages");
        badKey.Error.Should().Contain("refused the deploy key 'dk_unknown'");
        unreachable.Should().Be((1, string.Empty, unreachable.Error));
        unreachable.Error.Should().Contain("couldn't be reached");
        tooManyValues.Should().Be((1, string.Empty, tooManyValues.Error));
        tooManyValues.Error.Should().Contain("4.5.6");
    }

    [Test]
    [RequiresPostgres]
    public async Task Without_a_scheme_a_new_package_gets_three_part_on_an_anonymous_development_server()
    {
        await using var anonymous = await ServerInstance.StartAsync(this.database!.ConnectionString, allowAnonymous: true);
        var ci = new Ci(null, "refs/heads/main", "400") { Server = anonymous.Client.BaseAddress!.ToString() };

        var first = await this.VnrAsync(ci, "next", "-p", "semver/tool", "--base", "0.4", "--stage", "production");
        var rerun = await this.VnrAsync(ci, "next", "-p", "semver/tool", "--stage", "production");

        first.Out.Trim().Should().Be("0.4.0");
        first.Error.Should().Contain("has no scheme yet; setting three-part");
        rerun.Out.Trim().Should().Be("0.4.0");
    }

    private async Task<string> SetUpDeployKeyAsync(string pattern)
    {
        var adminToken = await this.Server.AdminTokenAsync();
        var account = await this.Server.SendAsync(HttpMethod.Post, "/v1/accounts", new JsonObject { ["name"] = "acme", ["kind"] = "organization" }, adminToken);
        account.Status.Should().Be(201);

        var generate = await this.VnrAsync(new Ci(null, null, null), "deploy-key", "generate", "--out", "ci");
        var add = await this.VnrAsync(new Ci(null, null, null), ["deploy-key", "add", pattern, "--account", "acme", "--name", "ci", "--public-key", "ci.pub", "--expires", "90d", .. this.AdminArguments()]);
        var list = await this.VnrAsync(new Ci(null, null, null), ["deploy-key", "list", "--account", "acme", .. this.AdminArguments()]);

        generate.Code.Should().Be(0, generate.Error);
        File.Exists(Path.Combine(this.Directory, "ci.pem")).Should().BeTrue();
        add.Code.Should().Be(0, add.Error);
        var keyId = add.Out.Trim();
        keyId.Should().StartWith("dk_");
        list.Out.Should().Contain(keyId).And.Contain(pattern);
        return keyId;
    }

    private string[] AdminArguments()
    {
        var path = Path.Combine(this.Directory, "admin.pem");
        if (!File.Exists(path))
        {
            File.WriteAllText(path, TestKeys.Admin.ExportPkcs8PrivateKeyPem());
        }

        return ["--server", this.Url, "--key-id", "admin", "--private-key", "admin.pem"];
    }

    private Ci CiEnvironment(string keyId, string gitRef, string runId) =>
        new(keyId, gitRef, runId) { PrivateKey = File.ReadAllText(Path.Combine(this.Directory, "ci.pem")), Server = this.Url };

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
