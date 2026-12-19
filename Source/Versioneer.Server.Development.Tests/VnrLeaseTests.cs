// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VnrLeaseTests.cs" company="Sundews">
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
/// The release pipeline with leases (ADR 0022): <c>vnr prepare</c> and <c>vnr conclude</c> as GitHub jobs with OIDC
/// tokens against a real server, in a scratch git repository, with the lease keeper run in-process.
/// </summary>
public sealed class VnrLeaseTests
{
    private const string Package = "nuget/Acme.Tool";
    private readonly List<Task<int>> keepers = [];
    private readonly List<KeeperStart> keeperStarts = [];
    private ScratchDatabase? database;
    private FakeOidcIssuer? issuer;
    private ServerInstance? server;
    private string? directory;
    private string? admin;

    private ServerInstance Server => this.server!;

    private FakeOidcIssuer Issuer => this.issuer!;

    private string Directory => this.directory!;

    private string Url => this.Server.Client.BaseAddress!.ToString();

    [Before(Test)]
    public async Task InitializeAsync()
    {
        this.directory = System.IO.Directory.CreateTempSubdirectory("vnr-lease-").FullName;
        if (TestDatabase.AdminConnectionString == null)
        {
            return;
        }

        this.database = await ScratchDatabase.CreateAsync();
        try
        {
            this.issuer = await FakeOidcIssuer.StartAsync();
            this.server = await ServerInstance.StartAsync(this.database.ConnectionString, false, this.Issuer.ServerArguments());
            this.admin = await this.Server.AdminTokenAsync();
            await this.Server.SendAsync(HttpMethod.Post, "/v1/accounts", new JsonObject { ["name"] = "acme", ["kind"] = "organization" }, this.admin);
            var policy = new JsonObject
            {
                ["name"] = "ci",
                ["issuer"] = "github",
                ["match"] = new JsonObject { ["repository"] = "acme/Acme.Tool" },
                ["allow"] = new JsonArray("stable", "prerelease", "bump"),
            };
            var applied = await this.Server.SendAsync(HttpMethod.Put, "/v1/accounts/acme/trust-policies", new JsonObject { ["package"] = "nuget/Acme*", ["policies"] = new JsonArray(policy) }, this.admin);
            applied.Status.Should().Be(200, applied.Body.ToString());
            File.WriteAllText(Path.Combine(this.Directory, "versioneer.yml"), $"server: {this.Url}\npackage: {Package}\nscheme: three-part\nbase: \"1.0\"\nstages:\n  production: {{}}\n  dev: {{ prerelease: \"u{{DateTime}}-{{Stage}}\" }}\n");
            File.WriteAllText(Path.Combine(this.Directory, "production.json"), """{"schema":1,"stage":"production","versionStage":"","buildPromotion":"none","isStable":true,"prefix":"","postfix":""}""");
            File.WriteAllText(Path.Combine(this.Directory, "development.json"), """{"schema":1,"stage":"development","versionStage":"dev","buildPromotion":"none","isStable":false,"prefix":"","postfix":""}""");
            File.WriteAllText(Path.Combine(this.Directory, "hotfix.json"), """{"schema":1,"stage":"production","versionStage":"","buildPromotion":"none","isStable":true,"prefix":"","postfix":"","hotfixBranch":true}""");
            File.WriteAllText(Path.Combine(this.Directory, "development-hotfix.json"), """{"schema":1,"stage":"development","versionStage":"dev","buildPromotion":"none","isStable":false,"prefix":"","postfix":"","hotfixBranch":true}""");
            await this.GitAsync("init", "-q", "-b", "main");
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
        await Task.WhenAll(this.keepers);
        if (this.server != null)
        {
            await this.server.DisposeAsync();
            this.server = null;
        }

        if (this.issuer != null)
        {
            await this.issuer.DisposeAsync();
            this.issuer = null;
        }

        if (this.database != null)
        {
            await this.database.DisposeAsync();
            this.database = null;
        }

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
    [RequiresPostgres]
    public async Task Each_stable_build_is_versioned_from_the_release_base_it_found_under_the_lease()
    {
        var first = await this.CommitAsync("first");
        var initial = await this.ReleaseAsync("2001", null);
        var second = await this.CommitAsync("=> minor");
        var minor = await this.ReleaseAsync("2002", "minor");
        await this.CommitAsync("a fix");
        var patch = await this.ReleaseAsync("2003", "patch");
        var releases = await this.Server.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Acme.Tool/versions?stable=true&withCommit=true", null, this.admin);

        initial.Prepared.Should().Match<Outputs>(x => x.BaseVersion == string.Empty && x.BaseCommit == string.Empty);
        initial.Version.Should().Be("1.0.0");
        minor.Prepared.Should().Match<Outputs>(x => x.BaseVersion == "1.0.0" && x.BaseCommit == first);
        minor.Version.Should().Be("1.1.0");
        patch.Prepared.BaseVersion.Should().Be("1.1.0");
        patch.Prepared.BaseCommit.Should().Be(second);
        patch.Version.Should().Be("1.1.1", "patch is the next patch of the release base on three-part");
        releases.Body.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("version").GetString()).Should().Equal("1.1.1", "1.1.0", "1.0.0");
        await Task.WhenAll(this.keepers);
        this.keepers.Select(x => x.Result).Should().Equal(0, 0, 0);
        this.keeperStarts.Should().HaveCount(3);
        this.keeperStarts.Should().AllSatisfy(x => x.Environment.Should().ContainKey("VERSIONEER_TOKEN", "VERSIONEER_ID_TOKEN is fixed, and the server exchanges a token once"));
        this.keeperStarts.Should().AllSatisfy(x => x.Arguments.Should().NotContain(y => y.Contains(x.Environment["VERSIONEER_TOKEN"], StringComparison.Ordinal)));
        var log = File.ReadAllText(Path.Combine(this.Directory, $"vnr-lease-{initial.Prepared.Lease}.log"));
        log.Should().Contain($"Keeping the lease {initial.Prepared.Lease} of {Package}").And.Contain("The lease ended");
    }

    [Test]
    [RequiresPostgres]
    public async Task A_build_waiting_in_line_finds_its_release_base_after_the_build_ahead_of_it_concluded()
    {
        await this.CommitAsync("first");
        await this.ReleaseAsync("2101", null);
        await this.CommitAsync("=> minor");
        var ahead = await this.VnrAsync("2102", Prepare());
        var aheadLease = Read(ahead.Output).Lease;
        var behindCommit = await this.CommitAsync("=> minor again");
        var errors = new StringWriter();
        var behind = this.VnrAsync("2103", Prepare(), errors, wait: TimeSpan.FromMilliseconds(20));
        await WaitForAsync(() => errors.ToString().Contains("Waiting for the lease of nuget/Acme.Tool: 1 run ahead in line.", StringComparison.Ordinal));
        await this.GitAsync("checkout", "-q", "HEAD~1");
        var concluded = await this.VnrAsync("2102", Conclude(aheadLease, "minor"));
        await this.GitAsync("checkout", "-q", "main");
        var waited = await behind;
        var behindOutputs = Read(waited.Output);
        var next = await this.VnrAsync("2103", Conclude(behindOutputs.Lease, "minor"));

        concluded.Code.Should().Be(0, concluded.Error);
        Read(concluded.Output).Version.Should().Be("1.1.0");
        waited.Code.Should().Be(0, errors.ToString());
        behindOutputs.BaseVersion.Should().Be("1.1.0", "the build ahead released 1.1.0 from the parent commit while this one waited");
        next.Code.Should().Be(0, next.Error);
        Read(next.Output).Version.Should().Be("1.2.0", "the bump applies to the release base found under the lease, so it can't fall behind 1.1.0");
        behindCommit.Should().NotBeNullOrEmpty();
    }

    [Test]
    [RequiresPostgres]
    public async Task An_older_commit_after_a_newer_release_is_refused_and_its_lease_released()
    {
        await this.CommitAsync("first");
        await this.ReleaseAsync("2201", null);
        var older = await this.CommitAsync("feature");
        await this.CommitAsync("=> minor");
        await this.ReleaseAsync("2202", "minor");
        await this.GitAsync("checkout", "-q", older);

        var prepared = await this.VnrAsync("2203", Prepare());
        var lease = Read(prepared.Output).Lease;
        var refused = await this.VnrAsync("2203", Conclude(lease, "minor"));
        var maintenance = await this.ReleaseAsync("2204", null);
        var state = await this.Server.SendAsync(HttpMethod.Get, $"/v1/packages/nuget/Acme.Tool/leases/{lease}", null, this.admin);

        Read(prepared.Output).BaseVersion.Should().Be("1.0.0");
        refused.Code.Should().Be(1);
        refused.Error.Should().Contain("OutOfOrder (409)").And.Contain($"Released the lease {lease} of {Package}.");
        state.Body.GetProperty("endReason").GetString().Should().Be("released");
        maintenance.Version.Should().Be("1.0.1", "no stable version above 1.0.0 is in line 1.0");
    }

    [Test]
    [RequiresPostgres]
    public async Task With_a_patch_step_a_branch_off_an_older_release_builds_a_hotfix_in_its_room()
    {
        var first = await this.CommitAsync("first");
        var initial = await this.ReleaseAsync("2601", null);
        var stepped = await this.Server.SendAsync(HttpMethod.Patch, "/v1/packages/nuget/Acme.Tool", new JsonObject { ["patchStep"] = 10 }, this.admin);
        await this.CommitAsync("a feature");
        var ordinary = await this.VnrAsync("2602", PrepareWithHotfix());
        var ordinaryVersion = await this.VnrAsync("2602", Conclude(Read(ordinary.Output).Lease, "patch"));
        await this.GitAsync("checkout", "-q", "-b", "hotfix", first);
        await this.CommitAsync("a fix");
        var hotfix = await this.VnrAsync("2603", PrepareWithHotfix("hotfix.json"));
        var hotfixVersion = await this.VnrAsync("2603", Conclude(Read(hotfix.Output).Lease, null, "hotfix.json"));
        await this.GitAsync("checkout", "-q", "-b", "another-hotfix", first);
        await this.CommitAsync("another fix");
        var second = await this.VnrAsync("2604", PrepareWithHotfix("hotfix.json"));
        var refused = await this.VnrAsync("2604", Conclude(Read(second.Output).Lease, "patch", "hotfix.json"));
        await this.GitAsync("checkout", "-q", "main");
        await this.CommitAsync("another feature");
        var next = await this.VnrAsync("2605", PrepareWithHotfix());
        var nextVersion = await this.VnrAsync("2605", Conclude(Read(next.Output).Lease, "patch"));

        initial.Version.Should().Be("1.0.0");
        stepped.Status.Should().Be(200, stepped.Body.ToString());
        ordinary.Output.Should().Contain("hotfix=false");
        ordinary.Error.Should().Contain("Not a hotfix branch (stage production matched no Hotfix group), so not a hotfix.");
        Read(ordinaryVersion.Output).Version.Should().Be("1.0.10", "the ordinary patches count in steps of 10");
        hotfix.Code.Should().Be(0, hotfix.Error);
        hotfix.Output.Should().Contain("baseVersion=1.0.0").And.Contain("hotfix=true");
        hotfix.Error.Should().Contain("On a hotfix branch (stage production matched Hotfix)").And.Contain("Hotfix of 1.0.0: 1.0.10");
        hotfixVersion.Code.Should().Be(0, hotfixVersion.Error);
        Read(hotfixVersion.Output).Version.Should().Be("1.0.1", "a hotfix is the next patch in the room of its base");
        hotfixVersion.Error.Should().Contain("a hotfix of the release base");
        second.Output.Should().Contain("hotfix=true");
        refused.Code.Should().Be(1);
        refused.Error.Should().Contain("HotfixRoomTaken (409)").And.Contain("1.0.1");
        next.Output.Should().Contain("baseVersion=1.0.10").And.Contain("hotfix=false");
        Read(nextVersion.Output).Version.Should().Be("1.0.20");
    }

    [Test]
    [RequiresPostgres]
    public async Task Main_taken_for_a_hotfix_after_a_branch_released_above_it_can_bump_to_a_new_line_with_hotfix_false()
    {
        var first = await this.CommitAsync("first");
        await this.ReleaseAsync("2701", null);
        await this.Server.SendAsync(HttpMethod.Patch, "/v1/packages/nuget/Acme.Tool", new JsonObject { ["patchStep"] = 10 }, this.admin);
        await this.GitAsync("checkout", "-q", "-b", "feature", first);
        await this.CommitAsync("a feature");
        var branch = await this.VnrAsync("2702", PrepareWithHotfix());
        var branchVersion = await this.VnrAsync("2702", Conclude(Read(branch.Output).Lease, "patch"));
        await this.GitAsync("checkout", "-q", "main");
        await this.CommitAsync("main moves on");
        var notHotfixBranch = await this.VnrAsync("2708", PrepareWithHotfix());
        await this.VnrAsync("2708", [.. Conclude(Read(notHotfixBranch.Output).Lease, null), "--job-status", "cancelled"]);
        var detected = await this.VnrAsync("2703", [.. PrepareWithHotfix(), "--hotfix", "auto"]);
        var minorRefused = await this.VnrAsync("2703", Conclude(Read(detected.Output).Lease, "minor"));
        var invalid = await this.VnrAsync("2704", [.. PrepareWithHotfix(), "--hotfix", "maybe"]);
        var ordinary = await this.VnrAsync("2705", [.. PrepareWithHotfix(), "--hotfix", "false"]);
        var patchRefused = await this.VnrAsync("2705", Conclude(Read(ordinary.Output).Lease, "patch"));
        var newLine = await this.VnrAsync("2706", [.. PrepareWithHotfix(), "--hotfix", "false"]);
        var newLineVersion = await this.VnrAsync("2706", Conclude(Read(newLine.Output).Lease, "minor"));
        await this.CommitAsync("an urgent fix");
        var forced = await this.VnrAsync("2707", [.. PrepareWithHotfix(), "--hotfix", "true"]);
        var forcedVersion = await this.VnrAsync("2707", Conclude(Read(forced.Output).Lease, null));

        Read(branchVersion.Output).Version.Should().Be("1.0.10");
        notHotfixBranch.Output.Should().Contain("baseVersion=1.0.0").And.Contain("hotfix=false", "main matched no Hotfix group, so it isn't looked at");
        detected.Output.Should().Contain("baseVersion=1.0.0").And.Contain("hotfix=true", "1.0.10 is on a history main isn't on, and --hotfix auto looks although main isn't a hotfix branch");
        detected.Error.Should().Contain("--hotfix auto: looking for a hotfix of the release base although not on a hotfix branch");
        minorRefused.Code.Should().Be(1);
        minorRefused.Error.Should().Contain("HotfixNotAllowed (409)").And.Contain("vnr prepare --hotfix false");
        invalid.Code.Should().Be(1);
        invalid.Error.Should().Contain("--hotfix 'maybe' must be auto, true or false.");
        ordinary.Code.Should().Be(0, ordinary.Error);
        ordinary.Output.Should().Contain("hotfix=false");
        ordinary.Error.Should().Contain("--hotfix false: an ordinary build from 1.0.0").And.NotContain("Hotfix of");
        patchRefused.Error.Should().Contain("OutOfOrder (409)", "an ordinary patch of 1.0.0 would land behind 1.0.10");
        newLineVersion.Code.Should().Be(0, newLineVersion.Error);
        Read(newLineVersion.Output).Version.Should().Be("1.1.0");
        forced.Output.Should().Contain("baseVersion=1.1.0").And.Contain("hotfix=true");
        Read(forcedVersion.Output).Version.Should().Be("1.1.1", "--hotfix true makes a hotfix in the room of the base");
    }

    [Test]
    [RequiresPostgres]
    public async Task Main_after_a_squash_merged_branch_release_is_an_ordinary_build_and_out_of_order_instead_of_a_hotfix()
    {
        var first = await this.CommitAsync("first");
        await this.ReleaseAsync("2801", null);
        await this.Server.SendAsync(HttpMethod.Patch, "/v1/packages/nuget/Acme.Tool", new JsonObject { ["patchStep"] = 10 }, this.admin);
        await this.GitAsync("checkout", "-q", "-b", "feature", first);
        await this.CommitAsync("a feature");
        var branch = await this.ReleaseAsync("2802", null);
        await this.GitAsync("checkout", "-q", "main");
        await this.CommitAsync("a feature (squashed)");

        var main = await this.VnrAsync("2803", PrepareWithHotfix());
        var refused = await this.VnrAsync("2803", Conclude(Read(main.Output).Lease, null));
        var versions = await this.Server.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Acme.Tool/versions?stable=true", null, this.admin);

        branch.Version.Should().Be("1.0.10", "the branch released an ordinary patch, tagged on the branch");
        main.Code.Should().Be(0, main.Error);
        main.Output.Should().Contain("baseVersion=1.0.0").And.Contain("hotfix=false");
        main.Error.Should().Contain("Not a hotfix branch (stage production matched no Hotfix group), so not a hotfix.").And.NotContain("Hotfix of");
        refused.Code.Should().Be(1);
        refused.Error.Should().Contain("OutOfOrder (409)", "with step 10 main isn't silently a hotfix of 1.0.0 (1.0.1)");
        versions.Body.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("version").GetString()).Should().Equal("1.0.10", "1.0.0");
    }

    [Test]
    [RequiresPostgres]
    public async Task A_prerelease_on_a_hotfix_branch_previews_the_next_patch_of_its_base_without_a_lease()
    {
        var first = await this.CommitAsync("first");
        await this.ReleaseAsync("2901", null);
        await this.Server.SendAsync(HttpMethod.Patch, "/v1/packages/nuget/Acme.Tool", new JsonObject { ["patchStep"] = 10 }, this.admin);
        await this.CommitAsync("a feature");
        await this.ReleaseAsync("2902", "patch");
        await this.GitAsync("checkout", "-q", "-b", "hotfix/crash", first);
        await this.CommitAsync("a fix");

        var prepared = await this.VnrAsync("2903", PrepareWithHotfix("development-hotfix.json"));
        var preview = await this.VnrAsync("2903", [.. Conclude(Leases.None, "patch", "development-hotfix.json"), "hotfix={Hotfix}{NL}"]);
        var again = await this.VnrAsync("2903", Conclude(Leases.None, null, "development-hotfix.json"));
        var ordinary = await this.VnrAsync("2904", [.. Conclude(Leases.None, null, "development-hotfix.json"), "--hotfix", "false"]);
        var offBranch = await this.VnrAsync("2905", Conclude(Leases.None, null, "development.json"));
        var stable = await this.Server.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Acme.Tool/versions?stable=true", null, this.admin);

        prepared.Code.Should().Be(0, prepared.Error);
        prepared.Output.Should().Contain("lease=none").And.Contain("baseVersion=1.0.0").And.Contain("hotfix=true");
        preview.Code.Should().Be(0, preview.Error);
        Read(preview.Output).Version.Should().MatchRegex(@"^1\.0\.1-u\d{8}-\d{6}-dev$", "a hotfix branch off 1.0.0 previews 1.0.1, not main's next ordinary 1.0.20");
        preview.Output.Should().Contain("hotfix=true");
        preview.Error.Should().Contain("Hotfix of 1.0.0: 1.0.10").And.Contain("a hotfix of the release base");
        again.Code.Should().Be(0, again.Error);
        Read(again.Output).Version.Should().StartWith("1.0.1-", "a re-run gets the same prerelease number back");
        ordinary.Code.Should().Be(0, ordinary.Error);
        Read(ordinary.Output).Version.Should().MatchRegex(@"^1\.0\.20-u\d{8}-\d{6}-dev$", "--hotfix false previews main's next ordinary patch");
        offBranch.Code.Should().Be(0, offBranch.Error);
        Read(offBranch.Output).Version.Should().StartWith("1.0.20-", "without a Hotfix match the prerelease is ordinary");
        stable.Body.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("version").GetString()).Should().Equal("1.0.10", "1.0.0");
    }

    [Test]
    [RequiresPostgres]
    public async Task A_prerelease_needs_no_lease_and_a_failed_job_only_releases_its_lease()
    {
        await this.CommitAsync("first");
        var prepared = await this.VnrAsync("2301", Prepare("development.json"));
        var prerelease = await this.VnrAsync("2301", Conclude(Leases.None, "patch", "development.json"));
        var stable = await this.VnrAsync("2302", Prepare());
        var lease = Read(stable.Output).Lease;
        var failed = await this.VnrAsync("2302", [.. Conclude(lease, "minor"), "--job-status", "failure"]);
        var state = await this.Server.SendAsync(HttpMethod.Get, $"/v1/packages/nuget/Acme.Tool/leases/{lease}", null, this.admin);
        var empty = await this.VnrAsync("2303", Conclude(string.Empty, "minor"));
        var stableWithoutLease = await this.VnrAsync("2303", Conclude(Leases.None, "minor"));
        var versions = await this.Server.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Acme.Tool/versions", null, this.admin);

        prepared.Code.Should().Be(0, prepared.Error);
        Read(prepared.Output).Should().Be(new Outputs("none", string.Empty, string.Empty, null));
        prerelease.Code.Should().Be(0, prerelease.Error);
        Read(prerelease.Output).Version.Should().MatchRegex(@"^1\.0\.0-u\d{8}-\d{6}-dev$");
        failed.Should().Match<(int Code, string Output, string Error)>(x => x.Code == 0 && x.Output == string.Empty);
        failed.Error.Should().Contain("The job failed: no version is allocated and the lease is released.");
        state.Body.GetProperty("endReason").GetString().Should().Be("released");
        empty.Code.Should().Be(1);
        stableWithoutLease.Code.Should().Be(1);
        stableWithoutLease.Error.Should().Contain("which are allocated under the lease vnr prepare takes");
        versions.Body.GetProperty("items").GetArrayLength().Should().Be(0, "nothing stable was allocated");
    }

    [Test]
    [RequiresPostgres]
    public async Task Cancelling_a_waiting_prepare_releases_its_place_in_line_and_a_shallow_clone_takes_no_lease()
    {
        await this.CommitAsync("first");
        await this.CommitAsync("second");
        var ahead = await this.VnrAsync("2401", Prepare());
        using var cancellation = new CancellationTokenSource();
        var errors = new StringWriter();

        var cancelled = await this.VnrAsync("2402", Prepare(), errors, cancellation: cancellation, cancelOnWait: true);
        var released = errors.ToString().Split(Environment.NewLine).Single(x => x.StartsWith("Released the lease ", StringComparison.Ordinal));
        var id = released.Split(' ')[3];
        var state = await this.Server.SendAsync(HttpMethod.Get, $"/v1/packages/nuget/Acme.Tool/leases/{id}", null, this.admin);
        var clone = Path.Combine(this.Directory, "shallow");
        await this.GitAsync("clone", "-q", "--depth", "1", new Uri(this.Directory).AbsoluteUri, clone);
        File.Copy(Path.Combine(this.Directory, "versioneer.yml"), Path.Combine(clone, "versioneer.yml"));
        var shallow = await this.VnrAsync("2403", [.. Prepare(), "--stage-file", Path.Combine(this.Directory, "production.json")], workingDirectory: clone);
        await this.VnrAsync("2401", [.. Conclude(Read(ahead.Output).Lease, null), "--job-status", "cancelled"]);

        cancelled.Code.Should().Be(1);
        errors.ToString().Should().Contain("vnr: cancelled.");
        state.Body.GetProperty("state").GetString().Should().Be("ended");
        state.Body.GetProperty("endReason").GetString().Should().Be("released");
        shallow.Should().Be((1, string.Empty, $"vnr: {ReleaseBase.ShallowMessage}{Environment.NewLine}"));
    }

    [Test]
    [RequiresPostgres]
    public async Task The_keeper_stops_when_the_hold_time_passed_or_the_lease_is_unknown()
    {
        await this.CommitAsync("first");
        var unknown = await this.VnrAsync("2501", ["lease", "keep", Package, Guid.NewGuid().ToString(), "--until", DateTime.UtcNow.AddMinutes(5).ToString("O"), "--server", this.Url]);
        var passed = await this.VnrAsync("2501", ["lease", "keep", Package, Guid.NewGuid().ToString(), "--until", DateTime.UtcNow.AddMinutes(-1).ToString("O"), "--server", this.Url]);

        unknown.Code.Should().Be(0, unknown.Error);
        unknown.Error.Should().Contain("The lease ended: ");
        passed.Code.Should().Be(0, passed.Error);
        passed.Error.Should().Contain("The hold time passed");
    }

    private static Outputs Read(string output)
    {
        var values = output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split('=', 2)).ToDictionary(x => x[0], x => x[1]);
        return new Outputs(values.GetValueOrDefault("lease"), values.GetValueOrDefault("baseVersion"), values.GetValueOrDefault("baseCommit"), values.GetValueOrDefault("version"));
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(20);
        }

        condition().Should().BeTrue();
    }

    private static string[] Prepare(string stageFile = "production.json") =>
        ["prepare", "--stage-file", stageFile, "-o", "lease={Lease}{NL}", "baseVersion={BaseVersion}{NL}", "baseCommit={BaseCommit}{NL}"];

    private static string[] PrepareWithHotfix(string stageFile = "production.json") =>
        ["prepare", "--stage-file", stageFile, "-o", "lease={Lease}{NL}", "baseVersion={BaseVersion}{NL}", "hotfix={Hotfix}{NL}"];

    private static string[] Conclude(string? lease, string? bump, string stageFile = "production.json") =>
        ["conclude", "--stage-file", stageFile, "--lease", lease ?? string.Empty, "--bump", bump ?? string.Empty, "--job-status", "success", "-o", "version={FullVersion}{NL}"];

    /// <summary>Runs the pipeline's prepare and conclude steps of one stable build.</summary>
    private async Task<(Outputs Prepared, string? Version)> ReleaseAsync(string runId, string? bump)
    {
        var prepared = await this.VnrAsync(runId, Prepare());
        prepared.Code.Should().Be(0, prepared.Error);
        var outputs = Read(prepared.Output);
        var concluded = await this.VnrAsync(runId, Conclude(outputs.Lease, bump));
        concluded.Code.Should().Be(0, concluded.Error);
        return (outputs, Read(concluded.Output).Version);
    }

    private async Task<string> CommitAsync(string message)
    {
        await this.GitAsync("commit", "-q", "--allow-empty", "-m", message);
        return await this.GitAsync("rev-parse", "HEAD");
    }

    private async Task<string> GitAsync(params string[] arguments)
    {
        var (exitCode, output, error) = await Git.RunAsync(
            this.Directory,
            CancellationToken.None,
            ["-c", "user.name=vnr", "-c", "user.email=vnr@example.com", "-c", "commit.gpgsign=false", "-c", "tag.gpgsign=false", .. arguments]);
        exitCode.Should().Be(0, error);
        return output.Trim();
    }

    /// <summary>
    /// A GitHub job's environment with a fixed OIDC token (<c>VERSIONEER_ID_TOKEN</c>) of its run, new for each step: the
    /// server refuses a token used twice, so the keeper a step starts must not exchange the step's token again.
    /// </summary>
    private Func<string, string?> Job(string runId)
    {
        var environment = new Dictionary<string, string?>
        {
            ["VERSIONEER_SERVER"] = this.Url,
            ["GITHUB_ACTIONS"] = "true",
            ["GITHUB_REF"] = "refs/heads/main",
            ["GITHUB_RUN_ID"] = runId,
            ["RUNNER_TEMP"] = this.Directory,
            ["VERSIONEER_ID_TOKEN"] = this.Issuer.GitHubToken(this.Server.Audience, runId: runId),
        };
        return name => environment.GetValueOrDefault(name);
    }

    private async Task<(int Code, string Output, string Error)> VnrAsync(
        string runId,
        string[] args,
        StringWriter? error = null,
        TimeSpan? wait = null,
        CancellationTokenSource? cancellation = null,
        bool cancelOnWait = false,
        string? workingDirectory = null)
    {
        using var output = new StringWriter();
        error ??= new StringWriter();
        var environment = this.Job(runId);
        var context = new CommandContext
        {
            Out = output,
            Error = error,
            Environment = environment,
            WorkingDirectory = workingDirectory ?? this.Directory,
            Delay = (_, token) =>
            {
                if (cancelOnWait)
                {
                    cancellation!.Cancel();
                    token.ThrowIfCancellationRequested();
                }

                return wait is { } delay ? Task.Delay(delay, token) : Task.CompletedTask;
            },
            StartKeeper = start =>
            {
                this.keeperStarts.Add(start);
                this.keepers.Add(this.KeepAsync(environment, start));
            },
        };
        var code = await Program.RunAsync(args, context, cancellation?.Token ?? CancellationToken.None);
        return (code, output.ToString(), error.ToString());
    }

    /// <summary>
    /// Runs the lease keeper in-process, renewing every 20 ms instead of 15 s. Like the detached process, it inherits
    /// the environment of the step that started it, with the same fixed OIDC token, and the keeper's variables on top.
    /// </summary>
    private Task<int> KeepAsync(Func<string, string?> environment, KeeperStart start)
    {
        var context = new CommandContext
        {
            Out = TextWriter.Null,
            Error = TextWriter.Null,
            Environment = name => start.Environment.TryGetValue(name, out var value) ? value : environment(name),
            WorkingDirectory = this.Directory,
            Delay = (_, token) => Task.Delay(TimeSpan.FromMilliseconds(20), token),
        };
        return Task.Run(() => Program.RunAsync([.. start.Arguments], context, CancellationToken.None));
    }

    /// <summary>The outputs of the prepare and conclude steps.</summary>
    private sealed record Outputs(string? Lease, string? BaseVersion, string? BaseCommit, string? Version);
}
