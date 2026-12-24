// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseBaseTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Client.Api;
using Versioneer.Client.Commands;
using Versioneer.Client.ReleaseStore;
using Versioneer.Client.Runs;

/// <summary>
/// The commit that is built, the release base <c>vnr prepare</c> and <c>vnr conclude</c> find from release tags and
/// pending markers (ADR 0022, ADR 0024), and the lease rules of <c>vnr prepare</c> and <c>vnr conclude</c>, against a
/// fake server, in a scratch clone of a local bare remote so the ancestry and
/// the pushes are real.
/// </summary>
public sealed class ReleaseBaseTests
{
    private const string Server = "https://versioneer.test/";
    private const string Run = "github.com/acme/Acme.Tool/1";
    private const string Yml = "package: nuget/Acme.Tool\nscheme: three-part\n";
    private static readonly DateTime Now = new(2026, 12, 26, 10, 20, 30, DateTimeKind.Utc);
    private TestRepositories? repositories;
    private string? remote;
    private string? directory;

    private TestRepositories Repositories => this.repositories!;

    private string Remote => this.remote!;

    private string Directory => this.directory!;

    [Before(Test)]
    public async Task CreateRepositoryAsync()
    {
        this.repositories = TestRepositories.Create("vnr-release-base-");
        this.remote = await this.Repositories.CreateBareAsync();
        this.directory = await this.Repositories.InitAsync("work");
        await this.GitAsync("remote", "add", "origin", this.Remote);
        File.WriteAllText(Path.Combine(this.Directory, "versioneer.yml"), Yml);
    }

    [After(Test)]
    public void DeleteRepository()
    {
        this.repositories?.Dispose();
        this.repositories = null;
    }

    [Test]
    public async Task The_commit_comes_from_the_option_else_git_else_the_CI()
    {
        var first = await this.CommitAsync("first");
        var head = await this.CommitAsync("second");
        using var server = new FakeServer();
        var (fromGit, _, _) = this.Context(server);
        var (fromCi, _, ciError) = this.Context(server, ("GITHUB_SHA", first.ToUpperInvariant()));
        var (sameAsCi, _, sameError) = this.Context(server, ("GITHUB_SHA", head));
        var outside = System.IO.Directory.CreateTempSubdirectory("vnr-no-repository-").FullName;
        File.WriteAllText(Path.Combine(outside, "versioneer.yml"), Yml);
        var ci = new Dictionary<string, string>(StringComparer.Ordinal) { ["GITHUB_ACTIONS"] = "true", ["GITHUB_REF"] = "refs/heads/main", ["GITHUB_SHA"] = first };
        var notInRepository = new CommandContext { Out = TextWriter.Null, Error = TextWriter.Null, Environment = ci.GetValueOrDefault, WorkingDirectory = outside, Handler = server };
        var commits = new List<string?>();

        try
        {
            (await Git.IsShallowAsync(outside, CancellationToken.None)).Should().BeNull("the temporary folder must be outside any git repository");
            commits.Add(await CommitOfAsync(fromGit, null));
            commits.Add(await CommitOfAsync(fromCi, null));
            commits.Add(await CommitOfAsync(sameAsCi, null));
            commits.Add(await CommitOfAsync(fromCi, "HEAD~1"));
            commits.Add(await CommitOfAsync(fromGit, head));
            commits.Add(await CommitOfAsync(notInRepository, null));
        }
        finally
        {
            System.IO.Directory.Delete(outside, true);
        }

        var unknown = () => CommitOfAsync(fromGit, "no-such-branch");

        commits.Should().Equal(head, head, head, first, head, first);
        ciError.ToString().Should().Contain($"vnr: warning: the CI's commit {first[..7]} isn't HEAD {head[..7]}, which is checked out and built here; vnr uses HEAD.");
        sameError.ToString().Should().NotContain("isn't HEAD");
        await unknown.Should().ThrowAsync<FormatException>().WithMessage("--commit 'no-such-branch' isn't a commit: *");
        server.Requests.Should().Be(0);
    }

    [Test]
    public async Task A_repository_git_cannot_read_is_an_error_and_not_a_folder_without_a_repository()
    {
        // As git answers for a checkout another user owns, or without git: a prerelease must not be numbered without the releases.
        File.WriteAllText(Path.Combine(this.Directory, ".git", "config"), "[core]\n\trepositoryformatversion = 99\n");

        var act = () => Git.IsShallowAsync(this.Directory, CancellationToken.None);

        await act.Should().ThrowAsync<ReleaseStoreException>().WithMessage("git can't read the repository of *: fatal: *99*");
    }

    [Test]
    public async Task The_release_base_is_the_highest_stable_release_tag_on_the_history()
    {
        var old = await this.CommitAsync("0.9.0");
        await this.TagAsync("v.0.9.0", "0.9.0");
        var release = await this.CommitAsync("1.0.0");
        await this.TagAsync("rc-1.0.0", "release candidate");
        await this.GitAsync("tag", "-a", "v.1.0.0", "-m", "1.0.0", "rc-1.0.0");
        await this.TagAsync("v1.5.0");
        var head = await this.CommitAsync("beta");
        await this.TagAsync("v.1.1.0-beta");
        await this.GitAsync("checkout", "-q", "-b", "side", old);
        await this.CommitAsync("side");
        await this.TagAsync("v.2.0.0");
        await this.GitAsync("checkout", "-q", "main");
        using var server = new FakeServer();
        var (context, _, error) = this.Context(server);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));

        var tagged = await FindAsync(session, head);
        var otherPattern = await FindAsync(session, head, "v*");

        tagged.Should().Be(new ReleaseBase.Found("1.0.0", release, "tag"), "a tag of a tag is peeled, a prerelease tag and a tag on another history don't count");
        tagged.Since.Should().Be($"commit:{release}");
        otherPattern.Should().Be(new ReleaseBase.Found("1.5.0", release, "tag"));
        error.ToString().Should().Contain($"Release base: 1.0.0 (commit {release[..7]}), from the release tag refs/tags/v.1.0.0: the highest release tag or pending marker on the history of {head[..7]}.");
        server.Requests.Should().Be(0, "the release base comes from git only");
    }

    [Test]
    public async Task There_is_no_release_base_before_the_first_release_and_a_repository_is_needed()
    {
        var head = await this.CommitAsync("first");
        using var server = new FakeServer();
        var (context, _, error) = this.Context(server);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));
        var outside = System.IO.Directory.CreateTempSubdirectory("vnr-no-repository-").FullName;

        var none = await FindAsync(session, head);
        var noRepository = () => ReleaseBase.RequireHistoryAsync(outside, CancellationToken.None);

        none.Should().Be(new ReleaseBase.Found(null, null, null));
        none.Since.Should().BeEmpty();
        error.ToString().Should().Contain($"No release yet: no release tag or pending marker matching v.* is on the history of {head[..7]}.");
        try
        {
            (await Git.IsShallowAsync(outside, CancellationToken.None)).Should().BeNull("the temporary folder must be outside any git repository");
            await noRepository.Should().ThrowAsync<FormatException>().WithMessage("vnr needs the git repository of the build to find the release base, and * isn't in one.");
        }
        finally
        {
            System.IO.Directory.Delete(outside, true);
        }
    }

    [Test]
    public async Task A_pending_marker_on_the_history_is_the_release_base_and_an_older_release_counts_past_many_newer_ones()
    {
        var first = await this.CommitAsync("1.0.6");
        await this.TagAsync("v.1.0.6");
        var release = await this.CommitAsync("1.0.7");
        await this.GitAsync("update-ref", "refs/versioneer/pending/v.1.0.7", release);
        var head = await this.CommitAsync("a fix");
        await this.GitAsync("checkout", "-q", "-b", "newer", first);
        for (var i = 0; i < GitRepositoryHistory.AncestorQueries + 4; i++)
        {
            await this.CommitAsync($"2.0.{i}");
            await this.TagAsync($"v.2.0.{i}");
        }

        await this.GitAsync("checkout", "-q", "main");
        using var server = new FakeServer();
        var (context, _, error) = this.Context(server);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));

        var found = await FindAsync(session, head);

        found.Should().Be(new ReleaseBase.Found("1.0.7", release, "marker"));
        error.ToString().Should().Contain("from the pending marker refs/versioneer/pending/v.1.0.7");
    }

    [Test]
    public async Task A_branch_off_an_older_release_that_diverged_from_a_newer_one_is_a_hotfix_with_a_patch_step()
    {
        await this.CommitAsync("1.3.0");
        var base10 = await this.CommitAsync("1.3.10");
        await this.TagAsync("v.1.3.10", "1.3.10");
        var main = await this.CommitAsync("1.3.20");
        await this.TagAsync("v.1.3.20");
        await this.GitAsync("checkout", "-q", "-b", "hotfix", base10);
        var head = await this.CommitAsync("the fix");
        using var server = new FakeServer();
        var (context, _, error) = this.Context(server);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));

        var hotfix = await FindAsync(session, head, step: 10);
        var stepOne = await FindAsync(session, head, step: 1);

        hotfix.Should().Be(new ReleaseBase.Found("1.3.10", base10, "tag", true));
        stepOne.Should().Be(new ReleaseBase.Found("1.3.10", base10, "tag", false), "with step 1 there is no room for a hotfix");
        error.ToString().Should().Contain($"Hotfix of 1.3.10: 1.3.20 (commit {main[..7]}) continued line 1.3 on another history, which {head[..7]} isn't on")
            .And.Contain("If this build continues the line instead (it is main), prepare it with --hotfix false and bump to a new line, or merge that history first.");
    }

    [Test]
    public async Task A_stale_build_of_an_older_commit_and_a_hotfix_of_its_own_base_are_not_hotfixes()
    {
        await this.CommitAsync("1.3.0");
        var base10 = await this.CommitAsync("1.3.10");
        await this.TagAsync("v.1.3.10");
        var stale = await this.CommitAsync("a feature");
        var main = await this.CommitAsync("1.3.20");
        await this.TagAsync("v.1.3.20");
        await this.GitAsync("checkout", "-q", "-b", "hotfix", base10);
        await this.CommitAsync("1.3.11");
        await this.TagAsync("v.1.3.11");
        await this.GitAsync("checkout", "-q", "main");
        var head = await this.CommitAsync("after 1.3.20");
        using var server = new FakeServer();
        var (context, _, error) = this.Context(server);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));

        var staleBuild = await FindAsync(session, stale, step: 10);
        var mainBuild = await FindAsync(session, head, step: 10);
        await this.GitAsync("tag", "-d", "v.1.3.20");
        var besideHotfix = await FindAsync(session, stale, step: 10);

        staleBuild.Should().Be(new ReleaseBase.Found("1.3.10", base10, "tag", false));
        error.ToString().Should().Contain($"Not a hotfix: {stale[..7]} is on the history of 1.3.20 (commit {main[..7]}), released after it");
        mainBuild.Should().Be(new ReleaseBase.Found("1.3.20", main, "tag", false));
        besideHotfix.Should().Be(new ReleaseBase.Found("1.3.10", base10, "tag", false), "1.3.11 is in the room of 1.3.10, so the next ordinary patch (1.3.20) continues above it");
    }

    [Test]
    public async Task A_hotfix_merged_back_is_the_base_of_main_and_tags_show_hotfixes_too()
    {
        await this.CommitAsync("1.3.0");
        var base10 = await this.CommitAsync("1.3.10");
        await this.TagAsync("v.1.3.10", "1.3.10");
        await this.CommitAsync("1.3.20");
        await this.TagAsync("v.1.3.20");
        await this.GitAsync("checkout", "-q", "-b", "hotfix", base10);
        var fix = await this.CommitAsync("1.3.11");
        await this.TagAsync("v.1.3.11");
        var hotfixHead = await this.CommitAsync("another fix");
        await this.GitAsync("checkout", "-q", "main");
        await this.GitAsync("merge", "-q", "--no-ff", "-m", "merge the hotfix", "hotfix");
        var merged = await this.GitAsync("rev-parse", "HEAD");
        using var server = new FakeServer();
        var (context, _, _) = this.Context(server);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));

        var onHotfixBranch = await FindAsync(session, hotfixHead, step: 10);
        var onMain = await FindAsync(session, merged, step: 10);

        onHotfixBranch.Should().Be(new ReleaseBase.Found("1.3.11", fix, "tag", true), "a hotfix of a hotfix: 1.3.20 continued the line elsewhere");
        onMain.Version.Should().Be("1.3.20");
        onMain.Hotfix.Should().BeFalse();
    }

    [Test]
    public async Task A_release_whose_commit_the_clone_lacks_leaves_the_build_no_hotfix_and_many_releases_are_asked_in_batches()
    {
        await this.CommitAsync("1.3.0");
        var base10 = await this.CommitAsync("1.3.10");
        var main = await this.CommitAsync("1.3.20");
        await this.GitAsync("checkout", "-q", "-b", "hotfix", base10);
        var head = await this.CommitAsync("the fix");
        const string Missing = "0123456789abcdef0123456789abcdef01234567";
        using var server = new FakeServer();
        var (context, _, error) = this.Context(server);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));
        var history = new GitRepositoryHistory(this.Directory);
        var many = Enumerable.Range(2, ReleaseBase.AncestryBatch + 20).Select(x => ($"1.3.{x * 10}", main)).Prepend(("1.3.20", main));

        var unknown = await ReleaseBase.IsHotfixAsync(session, history, "1.3.10", [("1.3.30", Missing), ("1.3.20", main), ("1.3.10", base10)], 10, head, false, CancellationToken.None);
        var manyReleases = await ReleaseBase.IsHotfixAsync(session, history, "1.3.10", many, 10, head, false, CancellationToken.None);

        unknown.Should().BeFalse("git can't tell whether the build is on the history of 1.3.30, so the out-of-order refusal stands");
        error.ToString().Should().Contain($"Not a hotfix: git can't tell whether {head[..7]} is on the history of 1.3.20 (commit {main[..7]}), 1.3.30 (commit {Missing[..7]})").And.Contain("--hotfix true");
        manyReleases.Should().BeTrue();
    }

    [Test]
    [Arguments(null, "Stage")]
    [Arguments("", "Stage")]
    [Arguments(" '' ", "Stage")]
    [Arguments("auto", "Auto")]
    [Arguments("True", "True")]
    [Arguments("false", "False")]
    public void The_hotfix_option_is_blank_auto_true_or_false(string? value, string expected) =>
        Hotfixes.Parse(value).ToString().Should().Be(expected, "blank follows the stage; it no longer means auto");

    [Test]
    public void Another_hotfix_value_is_refused()
    {
        var parse = () => Hotfixes.Parse("yes");

        parse.Should().Throw<FormatException>().WithMessage("--hotfix 'yes' must be auto, true or false. Leave it blank to look for a hotfix on the stage's hotfix branches only.");
    }

    [Test]
    [Arguments(null, false, 1, "none")]
    [Arguments(null, false, 10, "none")]
    [Arguments(null, true, 1, "none")]
    [Arguments(null, true, 10, "hotfix")]
    [Arguments("auto", false, 1, "none")]
    [Arguments("auto", false, 10, "hotfix")]
    [Arguments("auto", true, 1, "none")]
    [Arguments("auto", true, 10, "hotfix")]
    [Arguments("true", false, 1, "error")]
    [Arguments("true", false, 10, "hotfix")]
    [Arguments("true", true, 1, "error")]
    [Arguments("true", true, 10, "hotfix")]
    [Arguments("false", false, 1, "none")]
    [Arguments("false", false, 10, "none")]
    [Arguments("false", true, 1, "none")]
    [Arguments("false", true, 10, "none")]
    public async Task A_prerelease_looks_for_a_hotfix_on_a_hotfix_branch_or_when_told_and_only_with_a_patch_step(string? option, bool hotfixBranch, int step, string expected)
    {
        await this.CommitAsync("1.3.0");
        var base10 = await this.CommitAsync("1.3.10");
        await this.TagAsync("v.1.3.10", "1.3.10");
        await this.CommitAsync("1.3.20");
        await this.TagAsync("v.1.3.20", "1.3.20");
        await this.GitAsync("checkout", "-q", "-b", "hotfix", base10);
        var head = await this.CommitAsync("the fix");
        File.WriteAllText(Path.Combine(this.Directory, "versioneer.yml"), $"{Yml}patchStep: {step}\n");
        using var server = new FakeServer();
        var (context, _, error) = this.Context(server);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));
        var releases = LocalReleases.Create(session, null, null);
        var loads = 0;

        var act = () => Hotfixes.PrereleaseAsync(
            session,
            "nuget/Acme.Tool",
            releases.History,
            releases.Naming.TagPattern,
            token =>
            {
                loads++;
                return releases.LoadForPrereleaseAsync(head, true, token);
            },
            _ => Task.FromResult<(string?, string)>((head, "test")),
            Hotfixes.Parse(option),
            hotfixBranch,
            "development",
            LocalReleases.Scheme(session.Config, null, "nuget/Acme.Tool").PatchStep,
            CancellationToken.None);

        if (expected == "error")
        {
            await act.Should().ThrowAsync<FormatException>().WithMessage("--hotfix true, but nuget/Acme.Tool counts its patches in steps of 1, which leaves no room for a hotfix (HotfixNotAllowed).*patchStep in versioneer.yml*");
            return;
        }

        var found = await act();
        if (expected == "none")
        {
            found.Should().BeNull("nothing is looked up");
        }
        else
        {
            found.Should().Be(new ReleaseBase.Found("1.3.10", base10, "tag", true));
        }

        var asksNothing = option == "false" || (option == null && !hotfixBranch) || step == 1;
        loads.Should().Be(asksNothing ? 0 : 1, "the catalog is read only with a step above 1 when a hotfix is looked for");
        server.Requests.Should().Be(0, "the patch step comes from versioneer.yml");
        error.ToString().Should().Contain(option switch
        {
            null when hotfixBranch => "On a hotfix branch (stage development matched Hotfix): looking for a hotfix of the release base.",
            null => "Not a hotfix branch (stage development matched no Hotfix group), so not a hotfix.",
            "auto" when hotfixBranch => "--hotfix auto: looking for a hotfix of the release base (on a hotfix branch",
            "auto" => "--hotfix auto: looking for a hotfix of the release base although not on a hotfix branch",
            "true" => "--hotfix true: a hotfix of 1.3.10, without looking",
            _ => "--hotfix false: an ordinary prerelease, without looking",
        });
    }

    [Test]
    public async Task A_prerelease_on_a_hotfix_branch_previews_the_next_patch_of_its_base_with_conclude_and_prepare()
    {
        await this.CommitAsync("1.3.0");
        var base10 = await this.CommitAsync("1.3.10");
        await this.TagAsync("v.1.3.10", "1.3.10");
        await this.CommitAsync("1.3.20");
        await this.TagAsync("v.1.3.20", "1.3.20");
        await this.GitAsync("checkout", "-q", "-b", "hotfix", base10);
        await this.CommitAsync("the fix");
        this.WriteStages("patchStep: 10\n");
        File.WriteAllText(Path.Combine(this.Directory, "hotfix.json"), """{"schema":1,"stage":"development","versionStage":"dev","buildPromotion":"none","isStable":false,"prefix":"","postfix":"","hotfixBranch":true}""");
        using var server = new FakeServer();
        var (context, output, error) = this.Context(server);
        var outputs = new[] { ">|lease={Lease}{NL}", ">|baseVersion={BaseVersion}{NL}", ">|baseCommit={BaseCommit}{NL}", ">|hotfix={Hotfix}{NL}" };

        var concluded = await ConcludeCommand.RunAsync(context, Conclude("hotfix.json", Leases.None, "success", x => x with { Bump = "patch", OutputFormats = ["{FullVersion} hotfix={Hotfix}{NL}"] }), CancellationToken.None);
        var notHotfix = await ConcludeCommand.RunAsync(context, Conclude("hotfix.json", Leases.None, "success", x => x with { Hotfix = "false", OutputFormats = ["{FullVersion} hotfix={Hotfix}{NL}"] }), CancellationToken.None);
        var prepared = await PrepareCommand.RunAsync(context, new PrepareOptions(new ServerOptions(Server, "versioneer.yml"), "hotfix.json", OutputFormats: outputs, OutputFile: "github_output"), CancellationToken.None);

        concluded.Should().Be(0, error.ToString());
        notHotfix.Should().Be(0, error.ToString());
        prepared.Should().Be(0, error.ToString());
        server.Requests.Should().Be(0, "a prerelease asks the server nothing");
        output.ToString().Should().Contain("1.3.11-u20261226-102030-dev hotfix=true")
            .And.Contain("1.3.30-u20261226-102030-dev hotfix=false", "--hotfix false previews the next ordinary patch, above 1.3.20");
        error.ToString().Should().Contain("Hotfix of 1.3.10: 1.3.20").And.Contain("a hotfix preview of the release base").And.Contain("--hotfix false: an ordinary prerelease")
            .And.Contain("If this build continues the line instead (it is main), build the prerelease (vnr conclude) with --hotfix false, or merge that history first.")
            .And.NotContain("prepare it with --hotfix false", "a prerelease's hotfix is decided by vnr conclude, not by vnr prepare");
        File.ReadAllText(Path.Combine(this.Directory, "github_output")).Should().Be($"lease=none{Environment.NewLine}baseVersion=1.3.10{Environment.NewLine}baseCommit={base10}{Environment.NewLine}hotfix=true{Environment.NewLine}");
    }

    [Test]
    public async Task Conclude_honours_the_hotfix_option_on_a_stable_stage()
    {
        await this.CommitAsync("first");
        await this.TagAsync("v.1.0.0");
        await this.CommitAsync("second");
        await this.PushTagsAsync();
        this.WriteStages();
        using var server = new FakeServer();
        var (context, _, _) = this.Context(server);
        var lease = Guid.NewGuid().ToString();

        var concluded = () => ConcludeCommand.RunAsync(context, Conclude("production.json", lease, "success", x => x with { Hotfix = "true" }), CancellationToken.None);

        await concluded.Should().ThrowAsync<FormatException>().WithMessage("HotfixNotAllowed: *patchStep in versioneer.yml*", "with step 1 there is no room for the hotfix vnr prepare's Hotfix output asked for");
        server.Releases.Should().Equal(lease);
        server.Renewals.Should().Be(0);
    }

    [Test]
    public async Task Prepare_on_a_prerelease_stage_writes_lease_none_and_the_base_without_asking_the_server()
    {
        var first = await this.CommitAsync("first");
        await this.TagAsync("v.1.0.0", "1.0.0");
        await this.CommitAsync("second");
        this.WriteStages();
        using var server = new FakeServer();
        var (context, output, error) = this.Context(server);
        string[] formats = [">|lease={Lease}{NL}", ">|baseVersion={BaseVersion}{NL}", ">|baseCommit={BaseCommit}{NL}", ">|baseSource={BaseSource}{NL}", ">|baseSince={BaseSince}{NL}", ">|reused={ReusedVersion}{NL}"];

        var code = await PrepareCommand.RunAsync(context, new PrepareOptions(new ServerOptions(Server, "versioneer.yml"), "development.json", OutputFormats: formats, OutputFile: "github_output"), CancellationToken.None);
        var offline = await PrepareCommand.RunAsync(context, new PrepareOptions(new ServerOptions(Server, "versioneer.yml"), "development.json", OutputFormats: [">|offline={BaseVersion}{NL}"], OutputFile: "github_output", Offline: true), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        offline.Should().Be(0, error.ToString());
        server.Requests.Should().Be(0);
        File.ReadAllText(Path.Combine(this.Directory, "github_output")).Should().Be(string.Join(Environment.NewLine, "lease=none", "baseVersion=1.0.0", $"baseCommit={first}", "baseSource=tag", $"baseSince=commit:{first}", "reused=", "offline=1.0.0", string.Empty));
        output.ToString().Should().BeEmpty();
        error.ToString().Should().Contain("--offline: the release tags and pending markers come from the local refs only.");
    }

    [Test]
    public async Task Prepare_on_the_built_in_stage_none_writes_lease_none_and_a_failing_ls_remote_only_warns()
    {
        await this.CommitAsync("first");
        await this.GitAsync("remote", "set-url", "origin", Path.Combine(this.Repositories.Root, "no-such-remote.git"));
        File.WriteAllText(Path.Combine(this.Directory, "none.json"), """{"schema":1,"stage":"none","versionStage":"","buildPromotion":"none","prefix":"","postfix":""}""");
        using var server = new FakeServer();
        var (context, output, error) = this.Context(server);

        var code = await PrepareCommand.RunAsync(context, new PrepareOptions(new ServerOptions(Server, "versioneer.yml"), "none.json", OutputFormats: ["{Lease} {Stage} {IsStable} [{BaseVersion}]"]), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        output.ToString().Should().Be("none none False []");
        server.Requests.Should().Be(0);
        error.ToString().Should().Contain("Stage: none (built-in), which builds prereleases and needs no lease: lease none.")
            .And.Contain("vnr: warning: couldn't list the release tags and pending markers on origin");
    }

    [Test]
    [Arguments("success", "Success", null)]
    [Arguments("Succeeded", "Success", null)]
    [Arguments("SucceededWithIssues", "Success", null)]
    [Arguments("", "Success", null)]
    [Arguments(null, "Success", null)]
    [Arguments("failure", "Failure", null)]
    [Arguments("Failed", "Failure", null)]
    [Arguments("cancelled", "Cancelled", null)]
    [Arguments("canceled", "Cancelled", null)]
    [Arguments("Canceled", "Cancelled", null)]
    [Arguments("skipped", "Failure", "skipped")]
    public void Job_statuses_of_GitHub_and_Azure_Pipelines_are_understood(string? value, string expected, string? unknown)
    {
        ConcludeCommand.ParseJobStatus(value, out var actualUnknown).ToString().Should().Be(expected);
        actualUnknown.Should().Be(unknown);
    }

    [Test]
    [Arguments("15m", 900)]
    [Arguments("900s", 900)]
    [Arguments("1h", 3600)]
    [Arguments("20", 1200)]
    [Arguments("00:05:00", 300)]
    public void Lease_times_are_durations(string value, int seconds) =>
        PrepareCommand.ParseDuration(value).Should().Be(TimeSpan.FromSeconds(seconds));

    [Test]
    public async Task Conclude_without_success_only_releases_the_lease_and_writes_nothing()
    {
        await this.CommitAsync("first");
        using var server = new FakeServer();
        var (context, output, error) = this.Context(server);
        var lease = Guid.NewGuid().ToString();

        var failed = await ConcludeCommand.RunAsync(context, Conclude("missing.json", lease, "failure"), CancellationToken.None);
        var cancelled = await ConcludeCommand.RunAsync(context, Conclude("missing.json", lease, "cancelled"), CancellationToken.None);
        var unknown = await ConcludeCommand.RunAsync(context, Conclude("missing.json", Leases.None, "weird"), CancellationToken.None);
        var garbage = await ConcludeCommand.RunAsync(context, Conclude("missing.json", "x", "failure"), CancellationToken.None);

        failed.Should().Be(0);
        cancelled.Should().Be(0);
        unknown.Should().Be(0);
        garbage.Should().Be(0, "the job failed already; a lease that can't be read only gets a warning");
        server.Releases.Should().Equal(lease, lease);
        output.ToString().Should().BeEmpty();
        error.ToString().Should().Contain("vnr: warning: --job-status 'weird' isn't known; it counts as failure.").And.Contain("The job was cancelled: no version is reserved and the lease is released.")
            .And.Contain("vnr: warning: --lease 'x' is neither a lease ID from vnr prepare nor 'none'.");
    }

    [Test]
    public async Task Conclude_needs_a_lease_for_a_stable_stage_and_none_for_a_prerelease()
    {
        var head = await this.CommitAsync("first");
        this.WriteStages("base: \"1.2\"\n");
        using var server = new FakeServer();
        var (context, output, error) = this.Context(server);

        var empty = () => ConcludeCommand.RunAsync(context, Conclude("production.json", " ", "success"), CancellationToken.None);
        var stableWithoutLease = () => ConcludeCommand.RunAsync(context, Conclude("production.json", Leases.None, "success"), CancellationToken.None);
        var prerelease = await ConcludeCommand.RunAsync(context, Conclude("development.json", Leases.None, "success", x => x with { Bump = "patch" }), CancellationToken.None);
        var lease = Guid.NewGuid();
        var stable = await ConcludeCommand.RunAsync(context, Conclude("production.json", lease.ToString(), null, x => x with { Bump = "patch", OutputFormats = ["{FullVersion} allocated={Allocated} lineMoved={LineMoved} marker={MarkerId}{NL}"] }), CancellationToken.None);

        await empty.Should().ThrowAsync<FormatException>().WithMessage("--lease is empty: *");
        await stableWithoutLease.Should().ThrowAsync<FormatException>().WithMessage("production builds stable versions, which are reserved under the lease vnr prepare takes, but --lease is 'none'. *");
        prerelease.Should().Be(0, error.ToString());
        stable.Should().Be(0, error.ToString());
        server.Renewals.Should().Be(1, "the lease is renewed once, right before the marker is pushed");
        server.Releases.Should().Equal(lease.ToString("D"));
        error.ToString().Should().Contain("Bump: patch from --bump is none on three-part: dev builds prereleases, which never move the line.");
        var marker = await this.GitAsync("rev-parse", "refs/versioneer/pending/v.1.2.0");
        (await this.Repositories.GitAsync(this.Remote, "rev-parse", "refs/versioneer/pending/v.1.2.0")).Should().Be(marker);
        (await this.Repositories.GitAsync(this.Remote, "rev-parse", "refs/versioneer/pending/v.1.2.0^{commit}")).Should().Be(head);
        var message = await this.Repositories.GitAsync(this.Remote, "for-each-ref", "--format=%(contents)", "refs/versioneer/pending/v.1.2.0");
        message.Should().Contain("vnr pending release 1.2.0").And.Contain($"Versioneer-Run: {Run}").And.Contain("Versioneer-Run-Attempt: 1").And.Contain("Versioneer-Base: none").And.Contain("Versioneer-Stage: production").And.Contain("Versioneer-Bump: patch");
        output.ToString().Should().Contain("1.2.0-u20261226-102030-dev").And.Contain($"1.2.0 allocated=true lineMoved=true marker={marker}");
    }

    [Test]
    public async Task A_failed_numbering_with_a_lease_releases_it_and_pushes_nothing()
    {
        var first = await this.CommitAsync("first");
        await this.TagAsync("v.1.0.0");
        await this.CommitAsync("feature");
        await this.TagAsync("v.1.1.0");
        await this.PushTagsAsync();
        await this.GitAsync("checkout", "-q", "-b", "old", first);
        await this.CommitAsync("old fix");
        this.WriteStages();
        using var server = new FakeServer();
        var (context, _, _) = this.Context(server);
        var lease = Guid.NewGuid().ToString();

        var act = () => ConcludeCommand.RunAsync(context, Conclude("production.json", lease, "success", x => x with { Bump = "minor" }), CancellationToken.None);

        await act.Should().ThrowAsync<FormatException>().WithMessage("OutOfOrder: *1.1.0*");
        server.Releases.Should().Equal(lease);
        server.Renewals.Should().Be(0, "the numbering failed before the fence");
        (await this.Repositories.RunGitAsync(this.Remote, "for-each-ref", "refs/versioneer/")).Output.Should().BeEmpty();
    }

    [Test]
    public async Task Conclude_releases_the_lease_when_it_fails_before_the_numbering()
    {
        await this.CommitAsync("first");
        this.WriteStages();
        using var server = new FakeServer();
        var (context, _, _) = this.Context(server);
        var badBump = Guid.NewGuid().ToString();
        var noStageFile = Guid.NewGuid().ToString();
        var cancelled = Guid.NewGuid().ToString();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var invalidBump = () => ConcludeCommand.RunAsync(context, Conclude("production.json", badBump, "success", x => x with { Bump = "sideways" }), CancellationToken.None);
        var missingStageFile = () => ConcludeCommand.RunAsync(context, Conclude("missing.json", noStageFile, "success"), CancellationToken.None);
        var stopped = () => ConcludeCommand.RunAsync(context, Conclude("production.json", cancelled, "success"), cancellation.Token);

        await invalidBump.Should().ThrowAsync<FormatException>().WithMessage("*'sideways' isn't a bump*");
        await missingStageFile.Should().ThrowAsync<FormatException>().WithMessage("The stage file 'missing.json' doesn't exist.*");
        await stopped.Should().ThrowAsync<OperationCanceledException>();
        server.Releases.Should().Equal(badBump, noStageFile, cancelled);
    }

    [Test]
    public async Task Conclude_ignores_the_bump_on_a_calendar_scheme()
    {
        await this.CommitAsync("first");
        this.WriteStages();
        File.WriteAllText(Path.Combine(this.Directory, "versioneer.yml"), "package: nuget/Acme.Tool\nscheme: calendar:YYYY.MM.N\nstages:\n  production: {}\n  dev: { prerelease: \"u{DateTime}-{Stage}\" }\n");
        File.WriteAllText(Path.Combine(this.Directory, "analysis.json"), """{"bump":"minor","bumpAllowed":true}""");
        using var server = new FakeServer();
        var (context, output, error) = this.Context(server);
        var lease = Guid.NewGuid();

        var code = await ConcludeCommand.RunAsync(context, Conclude("production.json", lease.ToString(), "success", x => x with { Bump = "patch" }), CancellationToken.None);
        var prerelease = await ConcludeCommand.RunAsync(context, Conclude("development.json", Leases.None, "success", x => x with { Analysis = "analysis.json" }), CancellationToken.None);
        var explicitBump = () => ConcludeCommand.RunAsync(context, Conclude("development.json", Leases.None, "success", x => x with { Bump = "minor" }), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        prerelease.Should().Be(0, error.ToString());
        await explicitBump.Should().ThrowAsync<FormatException>().WithMessage("calendar:YYYY.MM.N has no bumps: the line moves with the date. The bump came from --bump.");
        server.Releases.Should().Equal(lease.ToString("D"));
        output.ToString().Should().Contain("2026.12.0").And.Contain("2026.12.1-u20261226-102030-dev");
        error.ToString().Should().Contain("Bump: patch from --bump is ignored on calendar:YYYY.MM.N: the line follows the date.")
            .And.Contain("Bump: minor from the analysis analysis.json is ignored on calendar:YYYY.MM.N: the line follows the date.");
    }

    [Test]
    public async Task Prepare_fetches_first_and_a_re_run_reuses_its_version_while_a_second_release_of_a_commit_is_refused()
    {
        var first = await this.CommitAsync("first");
        await this.TagAsync("v.1.0.0", "1.0.0");
        await this.GitAsync("push", "-q", "origin", "refs/tags/v.1.0.0");
        await this.GitAsync("tag", "-d", "v.1.0.0");
        var head = await this.CommitAsync("=> minor");
        await this.GitAsync("push", "-q", "origin", "main");
        this.WriteStages("patchStep: 10\n");
        using var server = new FakeServer();
        var (context, output, error) = this.Context(server);
        string[] formats = ["lease={Lease} base={BaseVersion} source={BaseSource} since={BaseSince} reused={ReusedVersion}{NL}"];

        var prepared = await PrepareCommand.RunAsync(context, Prepare(formats), CancellationToken.None);
        var concluded = await ConcludeCommand.RunAsync(context, Conclude("production.json", server.LastLease!, "success", x => x with { Bump = "minor", OutputFormats = ["version={Version}{NL}"] }), CancellationToken.None);
        var marker = await this.GitAsync("rev-parse", "refs/versioneer/pending/v.1.1.0");

        // Attempt 2 runs on another runner: a fresh clone, where only prepare's fetch brings attempt 1's marker in.
        var runner = await this.Repositories.CloneAsync(this.Remote, "runner-b");
        foreach (var file in new[] { "versioneer.yml", "production.json" })
        {
            File.Copy(Path.Combine(this.Directory, file), Path.Combine(runner, file));
        }

        (await this.Repositories.RunGitAsync(runner, "rev-parse", "--verify", "--quiet", "refs/versioneer/pending/v.1.1.0")).ExitCode.Should().NotBe(0, "the clone has no marker before prepare fetches");
        var (rerun, rerunOutput, rerunError) = this.ContextIn(runner, server, ("GITHUB_RUN_ATTEMPT", "2"));
        var again = await PrepareCommand.RunAsync(rerun, Prepare(formats), CancellationToken.None);
        var reused = await ConcludeCommand.RunAsync(rerun, Conclude("production.json", server.LastLease!, "success", x => x with { Bump = "major", OutputFormats = ["version={Version} reused={Reused} allocated={Allocated} marker={MarkerId}{NL}"] }), CancellationToken.None);
        var skipped = await CompleteCommand.RunAsync(rerun, new CompleteOptions(new ServerOptions(ConfigPath: "versioneer.yml"), "1.1.0", PublishOutcome: "skipped", OutputFormats: ["skipped={Result}{NL}"]), CancellationToken.None);
        var skippedWithMarker = await CompleteCommand.RunAsync(rerun, new CompleteOptions(new ServerOptions(ConfigPath: "versioneer.yml"), "1.1.0", marker, "skipped", OutputFormats: ["withMarker={Result}{NL}"]), CancellationToken.None);
        var (other, _, _) = this.Context(server, ("GITHUB_RUN_ID", "2"));
        var refused = () => PrepareCommand.RunAsync(other, Prepare(formats), CancellationToken.None);
        var forced = await PrepareCommand.RunAsync(other, Prepare(formats) with { ForceVersion = "3.0.0" }, CancellationToken.None);

        prepared.Should().Be(0, error.ToString());
        concluded.Should().Be(0, error.ToString());
        again.Should().Be(0, rerunError.ToString());
        reused.Should().Be(0, rerunError.ToString());
        forced.Should().Be(0);
        output.ToString().Should().Contain($"base=1.0.0 source=tag since=commit:{first} reused={Environment.NewLine}", "the tag was only on the remote: prepare fetched it first")
            .And.Contain("version=1.1.0");
        rerunOutput.ToString().Should().Contain($"base=1.0.0 source=tag since=commit:{first} reused=1.1.0{Environment.NewLine}");
        rerunOutput.ToString().Should().Contain($"version=1.1.0 reused=true allocated=false marker={Environment.NewLine}", "attempt 2 of the run gets the version of attempt 1 back, whatever the bump, but not its marker to delete");
        skipped.Should().Be(0, rerunError.ToString());
        skippedWithMarker.Should().Be(0, rerunError.ToString());
        rerunOutput.ToString().Should().Contain($"skipped=kept{Environment.NewLine}", "attempt 2 skipped its publish, but the marker is attempt 1's")
            .And.Contain($"withMarker=kept{Environment.NewLine}", "attempt 1's marker stays also with its object, e.g. from outputs a re-run of failed jobs kept");
        rerunError.ToString().Should().Contain($"Re-run of {Run}: 1.1.0 (pending marker refs/versioneer/pending/v.1.1.0) already belongs to this run")
            .And.Contain("it was reserved by attempt 1, not 2");
        (await this.Repositories.GitAsync(this.Remote, "rev-parse", "refs/versioneer/pending/v.1.1.0")).Should().Be(marker);
        await refused.Should().ThrowAsync<FormatException>().WithMessage($"{head[..7]} is reserved already by refs/versioneer/pending/v.1.1.0, run {Run}: a second release of the same commit is refused; pass --force-version to release it anyway, or delete the marker: git push origin :refs/versioneer/pending/v.1.1.0");
        server.Keepers.Should().Be(3, "the refused prepare released its lease before the keeper");
        (await this.Repositories.GitAsync(this.Remote, "for-each-ref", "--format=%(refname)", "refs/versioneer/")).Should().Be("refs/versioneer/pending/v.1.1.0", "the re-run pushed nothing");
    }

    [Test]
    public async Task Conclude_fetches_first_so_an_unmerged_marker_of_another_run_refuses_a_version_below_it()
    {
        var first = await this.CommitAsync("first");
        await this.TagAsync("v.1.0.0");
        await this.PushTagsAsync();
        var feature = await this.CommitAsync("feature");
        await this.GitAsync("push", "-q", "origin", $"{feature}:refs/versioneer/pending/v.1.1.0");
        await this.GitAsync("checkout", "-q", "-b", "old", first);
        await this.CommitAsync("old fix");
        await this.GitAsync("branch", "-D", "main");
        await this.GitAsync("update-ref", "-d", "refs/versioneer/pending/v.1.1.0");
        this.WriteStages();
        using var server = new FakeServer();
        var (context, _, _) = this.Context(server);
        var lease = Guid.NewGuid().ToString();

        var act = () => ConcludeCommand.RunAsync(context, Conclude("production.json", lease, "success", x => x with { Bump = "minor" }), CancellationToken.None);

        await act.Should().ThrowAsync<FormatException>().WithMessage("OutOfOrder: nuget/Acme.Tool has 1.1.0 in line 1.1, above the release base 1.0.0:*", "conclude fetched the marker of another run first");
        server.Releases.Should().Equal(lease);
    }

    [Test]
    public async Task Conclude_refuses_a_shallow_clone_and_releases_the_lease()
    {
        await this.CommitAsync("first");
        await this.CommitAsync("second");
        this.WriteStages();
        var shallow = this.Repositories.PathOf("shallow");
        await this.Repositories.GitAsync(this.Repositories.Root, "clone", "-q", "--depth", "1", new Uri(this.Directory).AbsoluteUri, shallow);
        foreach (var file in new[] { "versioneer.yml", "production.json" })
        {
            File.Copy(Path.Combine(this.Directory, file), Path.Combine(shallow, file));
        }

        using var server = new FakeServer();
        var (context, _, _) = this.Context(server);
        var inShallow = new CommandContext { Out = context.Out, Error = context.Error, Environment = context.Environment, WorkingDirectory = shallow, Handler = server, ReleaseStores = context.ReleaseStores, UtcNow = context.UtcNow };
        var lease = Guid.NewGuid().ToString();

        var act = () => ConcludeCommand.RunAsync(inShallow, Conclude("production.json", lease, "success"), CancellationToken.None);

        await act.Should().ThrowAsync<FormatException>().WithMessage(ReleaseBase.ShallowMessage);
        server.Releases.Should().Equal(lease);
    }

    [Test]
    public async Task Prepare_refuses_a_stable_hotfix_with_a_patch_step_of_1_or_without_a_release_base_and_releases_the_lease()
    {
        await this.CommitAsync("first");
        this.WriteStages();
        using var server = new FakeServer();
        var (context, _, _) = this.Context(server);

        var stepOfOne = () => PrepareCommand.RunAsync(context, Prepare([]) with { Hotfix = "true" }, CancellationToken.None);
        await stepOfOne.Should().ThrowAsync<FormatException>().WithMessage("--hotfix true, but nuget/Acme.Tool counts its patches in steps of 1, which leaves no room for a hotfix (HotfixNotAllowed). Leave --hotfix blank, or set patchStep in versioneer.yml to 10 or 100.");
        var firstLease = server.LastLease;
        this.WriteStages("patchStep: 10\n");
        var noBase = () => PrepareCommand.RunAsync(context, Prepare([]) with { Hotfix = "true" }, CancellationToken.None);
        await noBase.Should().ThrowAsync<FormatException>().WithMessage("--hotfix true, but no release of nuget/Acme.Tool is on the history of *: there is no release base to make a hotfix of (HotfixNotAllowed).");

        server.Releases.Should().Equal(firstLease, server.LastLease);
        server.Keepers.Should().Be(0, "both failed before the keeper");
    }

    [Test]
    public async Task A_prerelease_online_numbers_from_a_marker_only_the_remote_has_and_offline_from_the_local_refs()
    {
        var first = await this.CommitAsync("first");
        await this.TagAsync("v.1.0.0", "1.0.0");
        var head = await this.CommitAsync("second");
        await this.GitAsync("push", "-q", "origin", "main", "refs/tags/v.1.0.0");
        this.WriteStages();

        // Another runner reserved 1.0.5 at this build's commit; this clone hasn't fetched it.
        var runner = await this.Repositories.CloneAsync(this.Remote, "runner-b");
        await this.Repositories.TagAsync(runner, "pending", "vnr pending release 1.0.5", head);
        await this.Repositories.GitAsync(runner, "push", "-q", "origin", "refs/tags/pending:refs/versioneer/pending/v.1.0.5");
        using var server = new FakeServer();
        var (context, output, error) = this.Context(server);
        string[] formats = ["{FullVersion}{NL}"];

        var online = await ConcludeCommand.RunAsync(context, Conclude("development.json", Leases.None, "success", x => x with { OutputFormats = formats }), CancellationToken.None);
        var offline = await ConcludeCommand.RunAsync(context, Conclude("development.json", Leases.None, "success", x => x with { Offline = true, OutputFormats = formats }), CancellationToken.None);
        var prepared = await PrepareCommand.RunAsync(context, new PrepareOptions(new ServerOptions(Server, "versioneer.yml"), "development.json", OutputFormats: ["base={BaseVersion} source={BaseSource}{NL}"]), CancellationToken.None);

        online.Should().Be(0, error.ToString());
        offline.Should().Be(0, error.ToString());
        prepared.Should().Be(0, error.ToString());
        output.ToString().Should().Be(string.Join(Environment.NewLine, "1.0.6-u20261226-102030-dev", "1.0.1-u20261226-102030-dev", "base=1.0.5 source=marker", string.Empty));
        server.Requests.Should().Be(0);
        (await this.Repositories.RunGitAsync(this.Directory, "rev-parse", "--verify", "--quiet", "refs/versioneer/pending/v.1.0.5")).ExitCode.Should().NotBe(0, "a prerelease reads the remote with ls-remote and fetches nothing");
        first.Should().NotBe(head);
    }

    [Test]
    public async Task In_a_shallow_clone_prereleases_and_none_number_from_the_highest_release_but_a_hotfix_branch_needs_the_history()
    {
        await this.CommitAsync("first");
        await this.TagAsync("v.1.0.0", "1.0.0");
        await this.CommitAsync("second");
        await this.CommitAsync("third");
        await this.GitAsync("push", "-q", "origin", "main", "refs/tags/v.1.0.0");
        this.WriteStages();
        var shallow = this.Repositories.PathOf("shallow");
        await this.Repositories.GitAsync(this.Repositories.Root, "clone", "-q", "--depth", "1", new Uri(this.Remote).AbsoluteUri, shallow);
        (await this.Repositories.GitAsync(shallow, "rev-parse", "--is-shallow-repository")).Should().Be("true");
        foreach (var file in new[] { "versioneer.yml", "development.json" })
        {
            File.Copy(Path.Combine(this.Directory, file), Path.Combine(shallow, file));
        }

        using var server = new FakeServer();
        var (context, output, error) = this.ContextIn(shallow, server);

        var prepared = await PrepareCommand.RunAsync(context, new PrepareOptions(new ServerOptions(Server, "versioneer.yml"), "development.json", OutputFormats: ["base={BaseVersion}{NL}"]), CancellationToken.None);
        var concluded = await ConcludeCommand.RunAsync(context, Conclude("development.json", Leases.None, "success", x => x with { OutputFormats = ["conclude={FullVersion}{NL}"] }), CancellationToken.None);
        var none = await ConcludeCommand.RunAsync(context, new ConcludeOptions(new ServerOptions(Server, "versioneer.yml"), Leases.None, Stage: "none", OutputFormats: ["none={FullVersion}{NL}"]), CancellationToken.None);

        prepared.Should().Be(0, error.ToString());
        concluded.Should().Be(0, error.ToString());
        none.Should().Be(0, error.ToString());
        output.ToString().Should().Be(string.Join(Environment.NewLine, "base=1.0.0", "conclude=1.0.1-u20261226-102030-dev", "none=1.0.1-u20261226-102030-none", string.Empty));
        error.ToString().Should().Contain("The clone is shallow, so vnr can't tell which releases are on its history: the release base is the highest release tag or pending marker on any history, 1.0.0.");
        server.Requests.Should().Be(0);

        File.WriteAllText(Path.Combine(shallow, "versioneer.yml"), $"{Yml}patchStep: 10\nstages:\n  production: {{}}\n  dev: {{ prerelease: \"u{{DateTime}}-{{Stage}}\" }}\n");
        File.WriteAllText(Path.Combine(shallow, "hotfix.json"), """{"schema":1,"stage":"development","versionStage":"dev","buildPromotion":"none","isStable":false,"prefix":"","postfix":"","hotfixBranch":true}""");
        var hotfixBranch = () => ConcludeCommand.RunAsync(context, Conclude("hotfix.json", Leases.None, "success"), CancellationToken.None);
        var hotfixPrepare = () => PrepareCommand.RunAsync(context, new PrepareOptions(new ServerOptions(Server, "versioneer.yml"), "hotfix.json"), CancellationToken.None);

        await hotfixBranch.Should().ThrowAsync<FormatException>().WithMessage(ReleaseBase.ShallowMessage);
        await hotfixPrepare.Should().ThrowAsync<FormatException>().WithMessage(ReleaseBase.ShallowMessage);
    }

    private static PrepareOptions Prepare(string[] formats) =>
        new(new ServerOptions(Server, "versioneer.yml"), "production.json", OutputFormats: formats);

    private static ConcludeOptions Conclude(string stageFile, string? lease, string? jobStatus, Func<ConcludeOptions, ConcludeOptions>? change = null)
    {
        var options = new ConcludeOptions(new ServerOptions(Server, "versioneer.yml"), lease, jobStatus, StageFile: stageFile);
        return change == null ? options : change(options);
    }

    private static async Task<string?> CommitOfAsync(CommandContext context, string? option)
    {
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));
        return (await Builds.CommitWithSourceAsync(session, option, CancellationToken.None)).Commit;
    }

    private static async Task<ReleaseBase.Found> FindAsync(Session session, string head, string? tagPattern = null, int step = 1)
    {
        var releases = LocalReleases.Create(session, tagPattern, null);
        var catalog = await ReleaseCatalogs.LoadAsync(releases.Store, head, ReleaseSource.Local, CancellationToken.None);
        return await ReleaseBase.FromCatalogAsync(session, releases.History, catalog, catalog.Base, releases.Naming.TagPattern, head, step, false, CancellationToken.None);
    }

    private void WriteStages(string extra = "")
    {
        File.WriteAllText(Path.Combine(this.Directory, "versioneer.yml"), $"{Yml}{extra}stages:\n  production: {{}}\n  dev: {{ prerelease: \"u{{DateTime}}-{{Stage}}\" }}\n");
        File.WriteAllText(Path.Combine(this.Directory, "production.json"), """{"schema":1,"stage":"production","versionStage":"","buildPromotion":"none","isStable":true,"prefix":"","postfix":""}""");
        File.WriteAllText(Path.Combine(this.Directory, "development.json"), """{"schema":1,"stage":"development","versionStage":"dev","buildPromotion":"none","isStable":false,"prefix":"","postfix":""}""");
    }

    private async Task<string> CommitAsync(string message) => await this.Repositories.CommitAsync(this.Directory, message);

    private Task TagAsync(string name, string? message = null) => this.Repositories.TagAsync(this.Directory, name, message);

    private Task<string> GitAsync(params string[] arguments) => this.Repositories.GitAsync(this.Directory, arguments);

    private Task<string> PushTagsAsync() => this.GitAsync("push", "-q", "origin", "--tags");

    private (CommandContext Context, StringWriter Output, StringWriter Error) Context(HttpMessageHandler handler, params (string Name, string Value)[] extra) =>
        this.ContextIn(this.Directory, handler, extra);

    private (CommandContext Context, StringWriter Output, StringWriter Error) ContextIn(string workingDirectory, HttpMessageHandler handler, params (string Name, string Value)[] extra)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GITHUB_ACTIONS"] = "true",
            ["GITHUB_REF"] = "refs/heads/main",
            ["GITHUB_RUN_ID"] = "1",
            ["GITHUB_RUN_ATTEMPT"] = "1",
            ["GITHUB_SERVER_URL"] = "https://github.com",
            ["GITHUB_REPOSITORY"] = "acme/Acme.Tool",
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
            Environment = variables.GetValueOrDefault,
            WorkingDirectory = workingDirectory,
            Handler = handler,
            Delay = (_, _) => Task.CompletedTask,
            StartKeeper = _ => (handler as FakeServer)?.NoteKeeper(),
            UtcNow = () => Now,
            ReleaseStores = settings =>
            {
                var history = new GitRepositoryHistory(settings.Directory);
                return (history, new GitReleaseStore(settings.Directory, settings.Naming, history, new TaggerIdentity(variables.GetValueOrDefault, () => Now), this.Repositories.Environment));
            },
        };
        return (context, output, error);
    }

    /// <summary>
    /// Leases are taken held at once, polled, renewed (200) and released (204).
    /// Anything else fails: vnr numbers from the release tags and pending markers, not on the server.
    /// </summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        public int Requests { get; private set; }

        public List<string> Releases { get; } = [];

        public int Renewals { get; private set; }

        public int Keepers { get; private set; }

        public string? LastLease { get; private set; }

        public void NoteKeeper() => this.Keepers++;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(this.Respond(request));

        private static HttpResponseMessage Answer(HttpRequestMessage request, HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json"), RequestMessage = request };

        private static string Lease(string id)
        {
            var expires = DateTime.UtcNow.AddMinutes(2).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            var until = DateTime.UtcNow.AddMinutes(15).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            return $$"""{"id":"{{id}}","state":"held","position":0,"fence":1,"expiresAt":"{{expires}}","holdUntil":"{{until}}","endReason":null}""";
        }

        private HttpResponseMessage Respond(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/health/ready")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request };
            }

            this.Requests++;
            if (request.Method == HttpMethod.Delete)
            {
                this.Releases.Add(path[(path.LastIndexOf('/') + 1)..]);
                return new HttpResponseMessage(HttpStatusCode.NoContent) { RequestMessage = request };
            }

            if (path.EndsWith("/leases", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                this.LastLease = Guid.NewGuid().ToString("D");
                return Answer(request, HttpStatusCode.OK, Lease(this.LastLease));
            }

            if (path.Contains("/leases/", StringComparison.Ordinal) && !path.EndsWith("/base", StringComparison.Ordinal))
            {
                var id = path.Split('/')[6];
                if (path.EndsWith("/renew", StringComparison.Ordinal))
                {
                    this.Renewals++;
                }

                return Answer(request, HttpStatusCode.OK, Lease(id));
            }

            throw new InvalidOperationException($"vnr asked the server {request.Method} {path}, which neither vnr prepare nor vnr conclude does.");
        }
    }
}
