// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ConcludeLocalTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using NuGet.Versioning;
using TUnit.Core;
using Versioneer.Client.Commands;
using Versioneer.Client.ReleaseStore;
using Versioneer.Client.Runs;

/// <summary>
/// The local numbering of <c>vnr conclude</c> (ADR 0024) with a fake release store and history: the bump from
/// <c>--analysis</c>, the fence before the push, the reserve results, re-run reuse and the second-release refusal, and
/// that a prerelease asks the server nothing.
/// </summary>
public sealed class ConcludeLocalTests
{
    private const string Server = "https://versioneer.test/";
    private const string Run = "github.com/acme/Acme.Tool/5";
    private const string Commit = "1111111111111111111111111111111111111111";
    private const string BaseCommit = "2222222222222222222222222222222222222222";
    private const string OtherCommit = "3333333333333333333333333333333333333333";
    private static readonly DateTime Now = new(2026, 12, 26, 10, 20, 30, DateTimeKind.Utc);
    private string? directory;

    private string Directory => this.directory!;

    [Before(Test)]
    public void CreateDirectory()
    {
        this.directory = System.IO.Directory.CreateTempSubdirectory("vnr-conclude-local-").FullName;
        File.WriteAllText(Path.Combine(this.Directory, "versioneer.yml"), "package: nuget/Acme.Tool\nscheme: three-part\nstages:\n  production: {}\n  dev: { prerelease: \"u{DateTime}-{Stage}\" }\n");
        File.WriteAllText(Path.Combine(this.Directory, "production.json"), """{"schema":1,"stage":"production","versionStage":"","buildPromotion":"none","isStable":true,"prefix":"","postfix":""}""");
        File.WriteAllText(Path.Combine(this.Directory, "development.json"), """{"schema":1,"stage":"development","versionStage":"dev","buildPromotion":"none","isStable":false,"prefix":"","postfix":""}""");
    }

    [After(Test)]
    public void DeleteDirectory()
    {
        if (this.directory != null)
        {
            System.IO.Directory.Delete(this.directory, true);
            this.directory = null;
        }
    }

    [Test]
    [Arguments(null, "1.3.1-u20261226-102030-dev", "No analysis result at analysis.json: no bump.")]
    [Arguments("""{"bump":null,"bumpAllowed":true}""", "1.3.1-u20261226-102030-dev", null)]
    [Arguments("""{"bump":"none"}""", "1.3.1-u20261226-102030-dev", null)]
    [Arguments("""{"bump":"patch","bumpAllowed":true}""", "1.3.1-u20261226-102030-dev", "Bump: patch from the analysis analysis.json is none on three-part")]
    [Arguments("""{"schema":2,"bump":"minor","bumpAllowed":true,"findings":[]}""", "1.4.0-u20261226-102030-dev", "Bump: minor, from the analysis analysis.json.")]
    public async Task The_bump_comes_from_the_analysis_file(string? json, string expected, string? log)
    {
        if (json != null)
        {
            File.WriteAllText(Path.Combine(this.Directory, "analysis.json"), json);
        }

        using var server = new FakeServer();
        var store = new FakeStore { Local = [Tag("1.3.0", BaseCommit)] };
        var (context, output, error) = this.Context(server, store);

        var code = await ConcludeCommand.RunAsync(context, Conclude("development.json", Leases.None, x => x with { Analysis = "analysis.json" }), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        output.ToString().Trim().Should().Be(expected);
        server.Requests.Should().Be(0, "a prerelease asks the server nothing");
        store.Reserves.Should().BeEmpty("a prerelease pushes nothing");
        store.Syncs.Should().Be(0, "a prerelease fetches nothing");
        if (log != null)
        {
            error.ToString().Should().Contain(log);
        }
    }

    [Test]
    public async Task An_analysis_beyond_its_max_bump_together_with_bump_or_invalid_is_refused()
    {
        File.WriteAllText(Path.Combine(this.Directory, "analysis.json"), """{"bump":"major","bumpAllowed":false}""");
        File.WriteAllText(Path.Combine(this.Directory, "broken.json"), "{ not json");
        using var server = new FakeServer();
        var store = new FakeStore { Local = [Tag("1.3.0", BaseCommit)] };
        var (context, _, _) = this.Context(server, store);
        var lease = Guid.NewGuid().ToString();

        var notAllowed = () => ConcludeCommand.RunAsync(context, Conclude("production.json", lease, x => x with { Analysis = "analysis.json" }), CancellationToken.None);
        var both = () => ConcludeCommand.RunAsync(context, Conclude("development.json", Leases.None, x => x with { Analysis = "analysis.json", Bump = "minor" }), CancellationToken.None);
        var broken = () => ConcludeCommand.RunAsync(context, Conclude("development.json", Leases.None, x => x with { Analysis = "broken.json" }), CancellationToken.None);

        await notAllowed.Should().ThrowAsync<FormatException>().WithMessage("The analysis' bump major exceeds its --max-bump (analysis.json says bumpAllowed: false)*");
        await both.Should().ThrowAsync<FormatException>().WithMessage("give --analysis or --bump, not both*");
        await broken.Should().ThrowAsync<FormatException>().WithMessage("The analysis result broken.json isn't an sva result file*");
        server.Releases.Should().Equal(lease);
        store.Reserves.Should().BeEmpty();
    }

    [Test]
    [Arguments("none")]
    [Arguments("patch")]
    [Arguments("major")]
    public async Task A_stable_build_analyzed_against_a_marker_that_was_dropped_since_is_refused(string bump)
    {
        // vnr prepare found the marker 1.4.0 of a run that failed since, and sva compared with its commit.
        File.WriteAllText(Path.Combine(this.Directory, "analysis.json"), $$$"""{"bump":"{{{bump}}}","bumpAllowed":true,"base":{"name":"x","commit":"{{{OtherCommit}}}"}}""");
        using var server = new FakeServer();
        var store = new FakeStore { Local = [Tag("1.3.0", BaseCommit)] };
        var (context, output, _) = this.Context(server, store);
        var lease = Guid.NewGuid().ToString();

        var act = () => ConcludeCommand.RunAsync(context, Conclude("production.json", lease, x => x with { Analysis = "analysis.json" }), CancellationToken.None);

        await act.Should().ThrowAsync<FormatException>().WithMessage("The analysis compared with 3333333, but the release base is 1.3.0 (2222222) (ReleaseBaseChanged)*Re-run the job.");
        output.ToString().Should().BeEmpty();
        store.Reserves.Should().BeEmpty();
        server.Releases.Should().Equal([lease], "the next build in line needn't wait");
    }

    [Test]
    public async Task A_stable_build_analyzed_against_its_release_base_takes_the_bump()
    {
        File.WriteAllText(Path.Combine(this.Directory, "analysis.json"), $$$"""{"bump":"minor","bumpAllowed":true,"base":{"name":"x","commit":"{{{BaseCommit}}}"},"packages":[{"id":"Acme.Tool","base":"project","apiCompared":true,"apiNote":null}]}""");
        using var server = new FakeServer();
        var store = new FakeStore { Local = [Tag("1.3.0", BaseCommit)] };
        var (context, output, error) = this.Context(server, store);

        var code = await ConcludeCommand.RunAsync(context, Conclude("production.json", Guid.NewGuid().ToString(), x => x with { Analysis = "analysis.json" }), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        output.ToString().Trim().Should().Be("1.4.0");
    }

    [Test]
    [Arguments("patch", "\"it does not compile\"", "[]", "*public API of Acme.Tool (ApiNotCompared, analysis.json)*: it does not compile. *")]
    [Arguments("none", "null", "[\"The method A.B()\"]", "*(ApiNotCompared, analysis.json)*: changed declarations: The method A.B(). *")]
    [Arguments("minor", "null", "[]", null)]
    [Arguments("major", "\"it does not compile\"", "[]", null)]
    public async Task A_public_api_the_analysis_could_not_compare_stops_a_stable_build_only(string bump, string note, string declarations, string? message)
    {
        File.WriteAllText(Path.Combine(this.Directory, "analysis.json"), $$$"""{"bump":"{{{bump}}}","packages":[{"id":"Acme.Tool","apiCompared":false,"apiNote":{{{note}}},"changedDeclarations":{{{declarations}}}}]}""");
        using var server = new FakeServer();
        var store = new FakeStore { Local = [Tag("1.3.0", BaseCommit)] };
        var (context, _, _) = this.Context(server, store);
        var lease = Guid.NewGuid().ToString();

        var prerelease = await ConcludeCommand.RunAsync(context, Conclude("development.json", Leases.None, x => x with { Analysis = "analysis.json" }), CancellationToken.None);
        var stable = () => ConcludeCommand.RunAsync(context, Conclude("production.json", lease, x => x with { Analysis = "analysis.json" }), CancellationToken.None);

        prerelease.Should().Be(0, "a prerelease only previews the version");
        if (message == null)
        {
            await stable.Should().NotThrowAsync();
            store.Reserves.Should().ContainSingle();
        }
        else
        {
            await stable.Should().ThrowAsync<FormatException>().WithMessage(message);
            store.Reserves.Should().BeEmpty();
            server.Releases.Should().Equal(lease);
        }
    }

    [Test]
    [Arguments("missing.props", "The manifest '*missing.props' doesn't exist.")]
    [Arguments("versioneer.yml", "vnr can't read or write versions in 'versioneer.yml'.*")]
    [Arguments("Cargo.toml", "*Cargo.toml*")]
    public async Task A_manifest_that_cannot_be_written_fails_before_the_version_is_reserved(string manifest, string message)
    {
        File.WriteAllText(Path.Combine(this.Directory, "Cargo.toml"), "[workspace]\n");
        using var server = new FakeServer();
        var store = new FakeStore { Local = [Tag("1.3.0", BaseCommit)] };
        var (context, _, _) = this.Context(server, store);
        var lease = Guid.NewGuid().ToString();

        var act = () => ConcludeCommand.RunAsync(context, Conclude("production.json", lease, x => x with { Write = [manifest] }), CancellationToken.None);

        await act.Should().ThrowAsync<FormatException>().WithMessage(message);
        store.Reserves.Should().BeEmpty("the version's marker would be left behind");
        server.Releases.Should().Equal([lease], "the next build in line needn't wait");
    }

    [Test]
    public async Task A_backslash_in_the_configured_manifests_separates_folders_on_every_system()
    {
        var folder = System.IO.Directory.CreateDirectory(Path.Combine(this.Directory, "Source")).FullName;
        File.WriteAllText(Path.Combine(folder, "Directory.Build.props"), "<Project><PropertyGroup><Version>1.0.0</Version></PropertyGroup></Project>");
        File.AppendAllText(Path.Combine(this.Directory, "versioneer.yml"), "write: ['Source\\Directory.Build.props']\n");
        using var server = new FakeServer();
        var (context, output, error) = this.Context(server, new FakeStore { Local = [Tag("1.3.0", BaseCommit)] });

        var code = await ConcludeCommand.RunAsync(context, Conclude("development.json", Leases.None, x => x), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        File.ReadAllText(Path.Combine(folder, "Directory.Build.props")).Should().Contain($"<Version>{output.ToString().Trim()}</Version>");
    }

    [Test]
    public async Task A_stable_build_reserves_its_version_after_the_fence_and_releases_the_lease()
    {
        using var server = new FakeServer();
        var store = new FakeStore { Local = [Tag("1.3.0", BaseCommit)] };
        var (context, output, error) = this.Context(server, store);
        var lease = Guid.NewGuid().ToString();

        var code = await ConcludeCommand.RunAsync(context, Conclude("production.json", lease, x => x with { Bump = "minor", OutputFormats = ["{Version} {Allocated} {Reused} {LineMoved} {Hotfix} {MarkerId} {Bump}"] }), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        output.ToString().Should().Be("1.4.0 true false true false 0123456789abcdef0123456789abcdef01234567 minor");
        store.Syncs.Should().Be(1);
        store.Reserves.Should().ContainSingle().Which.Should().Be((NuGetVersion.Parse("1.4.0"), Commit, new MarkerTrailers(Run, 1, "1.3.0", BaseCommit, "production", "minor")));
        server.Log.Should().Equal($"renew {lease}", $"delete {lease}");
    }

    [Test]
    [Arguments("410")]
    [Arguments("soon")]
    [Arguments("hold")]
    public async Task A_lease_that_ended_or_ends_within_the_margin_stops_the_reservation(string renewal)
    {
        using var server = new FakeServer { Renewal = renewal };
        var store = new FakeStore { Local = [Tag("1.3.0", BaseCommit)] };
        var (context, _, _) = this.Context(server, store);
        var lease = Guid.NewGuid().ToString();

        var act = () => ConcludeCommand.RunAsync(context, Conclude("production.json", lease), CancellationToken.None);

        await act.Should().ThrowAsync<FormatException>().WithMessage($"The lease {lease} ended (*) before the version was reserved: another run may have numbered from refs without this run's; re-run the job.");
        store.Reserves.Should().BeEmpty();
        store.Checks.Should().Be(0);
        server.Releases.Should().Equal(lease);
    }

    [Test]
    [Arguments("taken", "refs/versioneer/pending/v.1.3.1 was reserved by another run (create-only push refused)*")]
    [Arguments("hidden", "origin hides refs/versioneer/pending/ from fetch and ls-remote (e.g. uploadpack.hideRefs)*")]
    [Arguments("refused", "origin refused refs/versioneer/pending/v.1.3.1 (deny updating a hidden ref)*")]
    [Arguments("tag", "refs/tags/v.1.3.1 exists on origin already (VersionExists)*")]
    [Arguments("marker", "refs/versioneer/pending/v.1.3.1 on origin is reserved by another run (VersionExists)*")]
    public async Task A_version_that_can_not_be_reserved_fails_and_releases_the_lease(string outcome, string message)
    {
        using var server = new FakeServer();
        var store = new FakeStore
        {
            Local = [Tag("1.3.0", BaseCommit)],
            Reserve = outcome switch
            {
                "taken" => new ReserveResult.Taken("abc"),
                "hidden" => new ReserveResult.Hidden(),
                "refused" => new ReserveResult.Refused("deny updating a hidden ref"),
                _ => null,
            },
            Remote = outcome switch
            {
                "tag" => new RemoteVersionState("refs/tags/v.1.3.1", "abc", OtherCommit, null, null, null),
                "marker" => new RemoteVersionState(null, null, null, "refs/versioneer/pending/v.1.3.1", "abc", OtherCommit),
                _ => RemoteVersionState.None,
            },
        };
        var (context, output, _) = this.Context(server, store);
        var lease = Guid.NewGuid().ToString();

        var act = () => ConcludeCommand.RunAsync(context, Conclude("production.json", lease), CancellationToken.None);

        await act.Should().ThrowAsync<FormatException>().WithMessage(message);
        server.Releases.Should().Equal(lease);
        output.ToString().Should().BeEmpty();
    }

    [Test]
    public async Task A_re_run_reuses_the_version_of_its_run_without_reserving_and_refuses_another_commit()
    {
        using var server = new FakeServer();
        var marker = new ReleaseRef(NuGetVersion.Parse("1.4.0"), ReleaseRefKind.Pending, "refs/versioneer/pending/v.1.4.0", "abcdef0123456789abcdef0123456789abcdef01", Commit, new MarkerTrailers(Run, 1, "1.3.0", BaseCommit, "production", "minor"), true);
        var store = new FakeStore { Local = [Tag("1.3.0", BaseCommit), marker] };
        var (context, output, error) = this.Context(server, store, ("GITHUB_RUN_ATTEMPT", "2"));
        var lease = Guid.NewGuid().ToString();
        var (elsewhere, _, _) = this.Context(server, store, ("GITHUB_SHA", OtherCommit));
        var otherLease = Guid.NewGuid().ToString();

        var code = await ConcludeCommand.RunAsync(context, Conclude("production.json", lease, x => x with { Bump = "major", Metadata = "build.7", OutputFormats = ["{FullVersion} {Line} {Allocated} {Reused} {LineMoved} {MarkerId}"] }), CancellationToken.None);
        var refused = () => ConcludeCommand.RunAsync(elsewhere, Conclude("production.json", otherLease), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        output.ToString().Should().Be("1.4.0+build.7 1.4 false true true ", "the marker is attempt 1's: without its MarkerId output, vnr complete --publish-outcome skipped keeps it");
        error.ToString().Should().Contain($"Re-run of {Run}: 1.4.0 (pending marker refs/versioneer/pending/v.1.4.0) already belongs to this run; nothing is reserved.");
        store.Reserves.Should().BeEmpty();
        await refused.Should().ThrowAsync<FormatException>().WithMessage($"Run {Run} got 1.4.0 (pending marker refs/versioneer/pending/v.1.4.0) for commit 1111111, but this attempt builds 3333333: a re-run must build the same commit. Start a new run.");
        server.Log.Should().Equal($"delete {lease}", $"delete {otherLease}");
    }

    [Test]
    public async Task A_stable_version_on_the_release_base_s_line_does_not_move_the_line_also_when_reused()
    {
        using var server = new FakeServer();
        var store = new FakeStore { Local = [Tag("1.3.0", BaseCommit)] };
        var (context, output, error) = this.Context(server, store);
        var marker = new ReleaseRef(NuGetVersion.Parse("1.3.1"), ReleaseRefKind.Pending, "refs/versioneer/pending/v.1.3.1", "abcdef0123456789abcdef0123456789abcdef01", Commit, new MarkerTrailers(Run, 1, "1.3.0", BaseCommit, "production", "patch"), true);
        var rerunStore = new FakeStore { Local = [Tag("1.3.0", BaseCommit), marker] };
        var (rerun, rerunOutput, rerunError) = this.Context(server, rerunStore, ("GITHUB_RUN_ATTEMPT", "2"));
        string[] formats = ["{Version} {Line} {Allocated} {Reused} {LineMoved}"];

        var none = await ConcludeCommand.RunAsync(context, Conclude("production.json", Guid.NewGuid().ToString(), x => x with { OutputFormats = formats }), CancellationToken.None);
        var patch = await ConcludeCommand.RunAsync(context, Conclude("production.json", Guid.NewGuid().ToString(), x => x with { Bump = "patch", OutputFormats = [.. formats.Select(f => "|" + f)] }), CancellationToken.None);
        var reused = await ConcludeCommand.RunAsync(rerun, Conclude("production.json", Guid.NewGuid().ToString(), x => x with { OutputFormats = formats }), CancellationToken.None);

        none.Should().Be(0, error.ToString());
        patch.Should().Be(0, error.ToString());
        reused.Should().Be(0, rerunError.ToString());
        output.ToString().Should().Be("1.3.1 1.3 true false false|1.3.1 1.3 true false false", "the next patch on A's line moves no line");
        rerunOutput.ToString().Should().Be("1.3.1 1.3 false true false");
        rerunStore.Reserves.Should().BeEmpty();
    }

    [Test]
    public async Task A_prerelease_given_a_lease_warns_releases_it_and_numbers_locally()
    {
        using var server = new FakeServer();
        var store = new FakeStore { Local = [Tag("1.3.0", BaseCommit)] };
        var (context, output, error) = this.Context(server, store);
        var lease = Guid.NewGuid().ToString();

        var code = await ConcludeCommand.RunAsync(context, Conclude("development.json", lease, x => x with { OutputFormats = ["{FullVersion} {Allocated} {MarkerId}"] }), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        output.ToString().Should().Be("1.3.1-u20261226-102030-dev false ");
        error.ToString().Should().Contain($"vnr: warning: dev builds prereleases, which need no lease; releasing the lease {lease}.");
        server.Log.Should().Equal($"delete {lease}");
        server.Releases.Should().Equal(lease);
        store.Syncs.Should().Be(0);
        store.Checks.Should().Be(0);
        store.Reserves.Should().BeEmpty();
    }

    [Test]
    public async Task A_second_release_of_a_commit_is_refused_unless_the_version_is_forced()
    {
        using var server = new FakeServer();
        var store = new FakeStore { Local = [Tag("1.3.0", Commit)] };
        var (context, output, error) = this.Context(server, store);
        var lease = Guid.NewGuid().ToString();
        var forcedLease = Guid.NewGuid().ToString();

        var refused = () => ConcludeCommand.RunAsync(context, Conclude("production.json", lease), CancellationToken.None);
        var taken = () => ConcludeCommand.RunAsync(context, Conclude("production.json", forcedLease, x => x with { ForceVersion = "1.3.0" }), CancellationToken.None);
        var forced = await ConcludeCommand.RunAsync(context, Conclude("production.json", forcedLease, x => x with { ForceVersion = "2.0.0" }), CancellationToken.None);

        await refused.Should().ThrowAsync<FormatException>().WithMessage("1111111 is released already as refs/tags/v.1.3.0: a second release of the same commit is refused; pass --force-version to release it anyway.");
        await taken.Should().ThrowAsync<FormatException>().WithMessage("VersionExists: 1.3.0 already exists for nuget/Acme.Tool.");
        forced.Should().Be(0, error.ToString());
        output.ToString().Trim().Should().Be("2.0.0");
        store.Reserves.Select(x => x.Version.ToNormalizedString()).Should().Equal("2.0.0");
    }

    [Test]
    public async Task A_forced_version_ignores_the_bump_the_analysis_and_the_base_and_outputs_the_bump_none()
    {
        File.WriteAllText(Path.Combine(this.Directory, "analysis.json"), """{"bump":"major","bumpAllowed":false}""");
        using var server = new FakeServer();
        var store = new FakeStore { Local = [Tag("1.3.0", BaseCommit)] };
        var (context, output, error) = this.Context(server, store);
        var lease = Guid.NewGuid().ToString();

        var code = await ConcludeCommand.RunAsync(context, Conclude("production.json", lease, x => x with { ForceVersion = "1.5.0", Analysis = "analysis.json", Base = "not a version", Parameter = "p", OutputFormats = ["{Version} {Bump} {Allocated}"] }), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        output.ToString().Should().Be("1.5.0 none true");
        store.Reserves.Should().ContainSingle().Which.Should().Be((NuGetVersion.Parse("1.5.0"), Commit, new MarkerTrailers(Run, 1, "1.3.0", BaseCommit, "production", "none")));
        error.ToString().Should().Contain("Version forced to 1.5.0 in stage production: reserving it instead of numbering one; --analysis, --base, --parameter ignored.");
        error.ToString().Should().NotContain("Bump:");
        server.Log.Should().Equal($"renew {lease}", $"delete {lease}");
    }

    [Test]
    public async Task A_prerelease_format_on_a_stable_stage_file_with_a_lease_warns_releases_it_and_numbers_locally()
    {
        using var server = new FakeServer();
        var store = new FakeStore { Local = [Tag("1.3.0", BaseCommit)] };
        var (context, output, error) = this.Context(server, store);
        var lease = Guid.NewGuid().ToString();

        var code = await ConcludeCommand.RunAsync(context, Conclude("production.json", lease, x => x with { PrereleaseFormat = "pre{DateTime}", OutputFormats = ["{FullVersion} {IsStable}"] }), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        output.ToString().Should().Be("1.3.1-pre20261226-102030 false");
        error.ToString().Should().Contain($"which need no lease; releasing the lease {lease}.");
        server.Log.Should().Equal($"delete {lease}");
        store.Reserves.Should().BeEmpty();
    }

    [Test]
    public async Task Without_a_run_identity_the_marker_has_no_run_trailers()
    {
        using var server = new FakeServer();
        var store = new FakeStore { Local = [Tag("1.3.0", BaseCommit)] };
        var (context, _, error) = this.Context(server, store, ("GITHUB_SERVER_URL", string.Empty));
        var lease = Guid.NewGuid().ToString();

        var code = await ConcludeCommand.RunAsync(context, Conclude("production.json", lease), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        store.Reserves.Should().ContainSingle().Which.Trailers.Should().Be(new MarkerTrailers(null, null, "1.3.0", BaseCommit, "production", "none"));
        error.ToString().Should().Contain("vnr: warning: the CI system names no run");
    }

    [Test]
    public async Task Without_a_stage_file_prepare_and_conclude_match_the_ref_or_take_the_stage_and_the_prerelease_options_apply()
    {
        File.WriteAllText(Path.Combine(this.Directory, "versioneer.yml"), "package: nuget/Acme.Tool\nscheme: three-part\nstages:\n  production: { match: \"refs/heads/main\" }\n  dev: { match: \"refs/heads/feature/(?<Postfix>.+)\", prerelease: \"u{DateTime}-{Stage}-{Postfix}\" }\n");
        using var server = new FakeServer();
        var store = new FakeStore { Local = [Tag("1.3.0", BaseCommit)] };
        var (context, output, error) = this.Context(server, store, ("GITHUB_REF", "refs/heads/feature/login/form"));
        var lease = Guid.NewGuid().ToString();
        var prepare = new PrepareOptions(new ServerOptions(Server, "versioneer.yml"), null, OutputFormats: ["prepare={Lease} {Stage} {IsStable} {BaseVersion}{NL}"]);

        var prepared = await PrepareCommand.RunAsync(context, prepare, CancellationToken.None);
        var preparedNone = await PrepareCommand.RunAsync(context, prepare with { Stage = "none" }, CancellationToken.None);
        var matched = await ConcludeCommand.RunAsync(context, Conclude(null, Leases.None, x => x with { OutputFormats = ["matched={FullVersion} {Stage}{NL}"] }), CancellationToken.None);
        var fromRef = await ConcludeCommand.RunAsync(context, Conclude(null, lease, x => x with { Ref = "refs/heads/main", Bump = "minor", OutputFormats = ["ref={FullVersion} {Stage} {IsStable}{NL}"] }), CancellationToken.None);
        var formatted = await ConcludeCommand.RunAsync(context, Conclude(null, Leases.None, x => x with { Stage = "production", PrereleaseFormat = "pre{DateTime}-{Postfix}", Postfix = "x/y", OutputFormats = ["formatted={FullVersion} {IsStable}{NL}"] }), CancellationToken.None);
        var both = () => ConcludeCommand.RunAsync(context, Conclude("development.json", Leases.None, x => x with { Stage = "dev" }), CancellationToken.None);

        prepared.Should().Be(0, error.ToString());
        preparedNone.Should().Be(0, error.ToString());
        matched.Should().Be(0, error.ToString());
        fromRef.Should().Be(0, error.ToString());
        formatted.Should().Be(0, error.ToString());
        await both.Should().ThrowAsync<FormatException>().WithMessage("--stage-file can't be combined with --stage*");
        output.ToString().Should().Be(string.Join(
            Environment.NewLine,
            "prepare=none dev False 1.3.0",
            "prepare=none none False 1.3.0",
            "matched=1.3.1-u20261226-102030-dev-login-form dev",
            "ref=1.4.0 production true",
            "formatted=1.3.1-pre20261226-102030-x-y false",
            string.Empty));
        store.Reserves.Select(x => x.Version.ToNormalizedString()).Should().Equal("1.4.0");
        server.Log.Should().Equal($"renew {lease}", $"delete {lease}");
    }

    private static ReleaseRef Tag(string version, string commit) =>
        new(NuGetVersion.Parse(version), ReleaseRefKind.Release, $"refs/tags/v.{version}", commit, commit, null, true);

    private static ConcludeOptions Conclude(string? stageFile, string lease, Func<ConcludeOptions, ConcludeOptions>? change = null)
    {
        var options = new ConcludeOptions(new ServerOptions(Server, "versioneer.yml"), lease, "success", StageFile: stageFile);
        return change == null ? options : change(options);
    }

    private (CommandContext Context, StringWriter Output, StringWriter Error) Context(HttpMessageHandler handler, FakeStore store, params (string Name, string Value)[] extra)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GITHUB_ACTIONS"] = "true",
            ["GITHUB_REF"] = "refs/heads/main",
            ["GITHUB_RUN_ID"] = "5",
            ["GITHUB_RUN_ATTEMPT"] = "1",
            ["GITHUB_SERVER_URL"] = "https://github.com",
            ["GITHUB_REPOSITORY"] = "acme/Acme.Tool",
            ["GITHUB_SHA"] = Commit,
        };
        foreach (var (name, value) in extra)
        {
            variables[name] = value;
        }

        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CommandContext
        {
            Out = output,
            Error = error,
            Environment = name => variables.TryGetValue(name, out var value) && value.Length > 0 ? value : null,
            WorkingDirectory = this.Directory,
            Handler = handler,
            Delay = (_, _) => Task.CompletedTask,
            UtcNow = () => Now,
            ReleaseStores = settings => (new FakeHistory(), store.With(settings.Naming)),
        };
        return (context, output, error);
    }

    /// <summary>A full clone where every commit is on HEAD's history and no release lies on another one.</summary>
    private sealed class FakeHistory : IRepositoryHistory
    {
        public Task<string?> ResolveRevisionAsync(string revision, CancellationToken cancellationToken) => Task.FromResult<string?>(revision.Length == 40 ? revision : null);

        public Task<bool?> IsShallowAsync(CancellationToken cancellationToken) => Task.FromResult<bool?>(false);

        public Task<string?> CurrentRefAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> CommitMessageAsync(string revision, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<IReadOnlySet<string>> InHistoryAsync(string head, IEnumerable<string> commits, CancellationToken cancellationToken) => Task.FromResult<IReadOnlySet<string>>(commits.ToHashSet());

        public Task<IReadOnlySet<string>?> DescendantsTowardsAsync(string commit, IEnumerable<string> tips, CancellationToken cancellationToken) => Task.FromResult<IReadOnlySet<string>?>(new HashSet<string>());
    }

    /// <summary>A store whose refs are given, which records syncs, checks and reservations.</summary>
    private sealed class FakeStore : IReleaseStore
    {
        private ReleaseNaming naming = ReleaseNaming.Create(null, null, null);

        public IReadOnlyList<ReleaseRef> Local { get; init; } = [];

        public ReserveResult? Reserve { get; init; }

        public RemoteVersionState Remote { get; init; } = RemoteVersionState.None;

        public int Syncs { get; private set; }

        public int Checks { get; private set; }

        public List<(NuGetVersion Version, string Commit, MarkerTrailers Trailers)> Reserves { get; } = [];

        public ReleaseStoreCapabilities Capabilities => new(null);

        public FakeStore With(ReleaseNaming value)
        {
            this.naming = value;
            return this;
        }

        public Task SyncAsync(CancellationToken cancellationToken)
        {
            this.Syncs++;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ReleaseRef>> ListLocalAsync(string? head, CancellationToken cancellationToken) => Task.FromResult(this.Local);

        public Task<IReadOnlyList<ReleaseRef>> ListRemoteAsync(string? head, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ReleaseRef>>([]);

        public Task<RemoteVersionState> CheckRemoteAsync(NuGetVersion version, CancellationToken cancellationToken)
        {
            this.Checks++;
            return Task.FromResult(this.Remote);
        }

        public Task<ReserveResult> ReserveAsync(NuGetVersion version, string commit, MarkerTrailers trailers, CancellationToken cancellationToken)
        {
            this.Reserves.Add((version, commit, trailers));
            return Task.FromResult(this.Reserve ?? new ReserveResult.Created("0123456789abcdef0123456789abcdef01234567"));
        }

        public Task<CompleteResult> CompleteAsync(NuGetVersion version, RunIdentity? run, string? markerId, CancellationToken cancellationToken) => throw new NotSupportedException(this.naming.TagRef(version));

        public Task<AbandonResult> AbandonAsync(NuGetVersion version, RunIdentity? run, string? markerId, CancellationToken cancellationToken) => throw new NotSupportedException(this.naming.MarkerRef(version));

        public Task<IReadOnlyDictionary<string, string>> LocalRefsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<StoredRef>> InspectAsync(ReleaseSource source, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CreateTagResult> CreateTagAsync(NuGetVersion version, string commit, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>Answers lease renewals (held, or <see cref="Renewal"/>: <c>410</c>, <c>soon</c> or <c>hold</c>) and releases; anything else fails.</summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        public string? Renewal { get; init; }

        public int Requests { get; private set; }

        public List<string> Log { get; } = [];

        public List<string> Releases { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Requests++;
            var path = request.RequestUri!.AbsolutePath;
            path.Should().StartWith("/v1/packages/nuget/Acme.Tool/leases/");
            var id = path.Split('/')[6];
            if (request.Method == HttpMethod.Delete)
            {
                this.Log.Add($"delete {id}");
                this.Releases.Add(id);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent) { RequestMessage = request });
            }

            path.Should().EndWith("/renew");
            this.Log.Add($"renew {id}");
            if (this.Renewal == "410")
            {
                return Task.FromResult(Answer(request, HttpStatusCode.Gone, """{"title":"LeaseEnded","status":410,"detail":"The lease ended (lapsed).","code":"LeaseEnded"}"""));
            }

            // "soon": the renewal ends within the fence's margin; "hold": the renewal lasts, but the hold time doesn't.
            var expires = DateTime.UtcNow.AddSeconds(this.Renewal == "soon" ? 30 : 120).ToString("O", CultureInfo.InvariantCulture);
            var until = (this.Renewal == "hold" ? DateTime.UtcNow.AddSeconds(30) : DateTime.UtcNow.AddMinutes(15)).ToString("O", CultureInfo.InvariantCulture);
            return Task.FromResult(Answer(request, HttpStatusCode.OK, $$"""{"id":"{{id}}","state":"held","position":0,"fence":1,"expiresAt":"{{expires}}","holdUntil":"{{until}}","endReason":null}"""));
        }

        private static HttpResponseMessage Answer(HttpRequestMessage request, HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json"), RequestMessage = request };
    }
}
