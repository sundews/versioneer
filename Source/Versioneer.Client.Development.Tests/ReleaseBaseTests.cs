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
using Versioneer.Client.Runs;

/// <summary>
/// The commit vnr sends, the release base <c>vnr prepare</c> finds (ADR 0022), and the lease rules of
/// <c>vnr prepare</c>, <c>vnr conclude</c> and the lease-less stable requests, against a fake server, in a scratch git
/// repository so the ancestry is real.
/// </summary>
public sealed class ReleaseBaseTests
{
    private const string Server = "https://versioneer.test/";
    private const string ReleasesPath = "/v1/packages/nuget/Acme.Tool/versions?stable=true&withCommit=true&limit=1000";
    private const string PackagePath = "/v1/packages/nuget/Acme.Tool";
    private string? directory;

    private string Directory => this.directory!;

    [Before(Test)]
    public async Task CreateRepositoryAsync()
    {
        this.directory = System.IO.Directory.CreateTempSubdirectory("vnr-release-base-").FullName;
        File.WriteAllText(Path.Combine(this.Directory, "versioneer.yml"), "package: nuget/Acme.Tool\nscheme: three-part\n");
        await this.GitAsync("init", "-q", "-b", "main");
    }

    [After(Test)]
    public void DeleteRepository()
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
    public async Task The_commit_comes_from_the_option_else_git_else_the_CI()
    {
        var first = await this.CommitAsync("first");
        var head = await this.CommitAsync("second");
        using var server = new FakeServer();
        var (fromGit, _, _) = this.Context(server);
        var (fromCi, _, ciError) = this.Context(server, ("GITHUB_SHA", first.ToUpperInvariant()));
        var (sameAsCi, _, sameError) = this.Context(server, ("GITHUB_SHA", head));
        var outside = System.IO.Directory.CreateTempSubdirectory("vnr-no-repository-").FullName;
        File.WriteAllText(Path.Combine(outside, "versioneer.yml"), "package: nuget/Acme.Tool\nscheme: three-part\n");
        var ci = new Dictionary<string, string>(StringComparer.Ordinal) { ["GITHUB_ACTIONS"] = "true", ["GITHUB_REF"] = "refs/heads/main", ["GITHUB_SHA"] = first };
        var notInRepository = new CommandContext { Out = TextWriter.Null, Error = TextWriter.Null, Environment = ci.GetValueOrDefault, WorkingDirectory = outside, Handler = server };

        try
        {
            (await Git.IsShallowAsync(outside, CancellationToken.None)).Should().BeNull("the temporary folder must be outside any git repository");
            await NextCommand.RunAsync(fromGit, Options(), CancellationToken.None);
            await NextCommand.RunAsync(fromCi, Options(), CancellationToken.None);
            await NextCommand.RunAsync(sameAsCi, Options(), CancellationToken.None);
            await NextCommand.RunAsync(fromCi, Options() with { Commit = "HEAD~1" }, CancellationToken.None);
            await NextCommand.RunAsync(fromGit, Options() with { Commit = head }, CancellationToken.None);
            await NextCommand.RunAsync(notInRepository, Options(), CancellationToken.None);
        }
        finally
        {
            System.IO.Directory.Delete(outside, true);
        }

        var unknown = () => NextCommand.RunAsync(fromGit, Options() with { Commit = "no-such-branch" }, CancellationToken.None);

        server.Bodies.Select(x => x.Commit).Should().Equal(head, head, head, first, head, first);
        ciError.ToString().Should().Contain($"vnr: warning: the CI's commit {first[..7]} isn't HEAD {head[..7]}, which is checked out and built here; vnr uses HEAD.");
        sameError.ToString().Should().NotContain("isn't HEAD");
        await unknown.Should().ThrowAsync<FormatException>().WithMessage("--commit 'no-such-branch' isn't a commit: *");
    }

    [Test]
    public async Task Record_logs_the_commit_it_sends_and_warns_outside_CI()
    {
        var head = await this.CommitAsync("first");
        using var server = new FakeServer();
        var (inCi, _, ciError) = this.Context(server);
        var local = new StringWriter();
        var outsideCi = new CommandContext { Out = TextWriter.Null, Error = local, Environment = _ => null, WorkingDirectory = this.Directory, Handler = server };

        await VersionCommands.RecordAsync(inCi, new RecordOptions(new ServerOptions(Server, "versioneer.yml"), "1.4.0"), CancellationToken.None);
        await VersionCommands.RecordAsync(outsideCi, new RecordOptions(new ServerOptions(Server, "versioneer.yml"), "1.4.0"), CancellationToken.None);

        server.Records.Should().Equal(head, head);
        ciError.ToString().Should().Contain($"Recording 1.4.0 with the commit {head}, from git's HEAD.");
        local.ToString().Should().Contain($"vnr: warning: recording 1.4.0 with git's HEAD {head} as its commit, the release base of every build whose history contains it. Pass --commit with the commit it was built from if that is another one.");
    }

    [Test]
    public async Task The_release_base_falls_back_to_the_highest_stable_tag_on_the_history()
    {
        var old = await this.CommitAsync("0.9.0");
        await this.GitAsync("tag", "-a", "v.0.9.0", "-m", "0.9.0");
        var release = await this.CommitAsync("1.0.0");
        await this.GitAsync("tag", "-a", "rc-1.0.0", "-m", "release candidate");
        await this.GitAsync("tag", "-a", "v.1.0.0", "-m", "1.0.0", "rc-1.0.0");
        await this.GitAsync("tag", "v1.5.0");
        var head = await this.CommitAsync("beta");
        await this.GitAsync("tag", "v.1.1.0-beta");
        await this.GitAsync("checkout", "-q", "-b", "side", old);
        await this.CommitAsync("side");
        await this.GitAsync("tag", "v.2.0.0");
        await this.GitAsync("checkout", "-q", "main");
        using var server = new FakeServer();
        var (context, _, error) = this.Context(server);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));

        var tagged = await ReleaseBase.FindAsync(session, "nuget/Acme.Tool", head, null, CancellationToken.None);
        var otherPattern = await ReleaseBase.FindAsync(session, "nuget/Acme.Tool", head, "v*", CancellationToken.None);

        tagged.Should().Be(new ReleaseBase.Found("1.0.0", release, "tag"));
        otherPattern.Should().Be(new ReleaseBase.Found("1.5.0", release, "tag"));
        error.ToString().Should().Contain($"Release base: 1.0.0 (commit {release[..7]}), from the tag v.1.0.0: no version of nuget/Acme.Tool with a commit is on the history of {head[..7]}.");
        server.Lists.Should().Be(2, "the server is asked first; it doesn't know the package");
    }

    [Test]
    public async Task There_is_no_release_base_before_the_first_release_and_a_repository_is_needed()
    {
        var head = await this.CommitAsync("first");
        using var server = new FakeServer { ReleasesJson = _ => Page() };
        var (context, _, error) = this.Context(server);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));
        var outside = System.IO.Directory.CreateTempSubdirectory("vnr-no-repository-").FullName;

        var none = await ReleaseBase.FindAsync(session, "nuget/Acme.Tool", head, null, CancellationToken.None);
        var noRepository = () => ReleaseBase.RequireHistoryAsync(outside, CancellationToken.None);

        none.Should().Be(new ReleaseBase.Found(null, null, null));
        error.ToString().Should().Contain($"No release yet: no version of nuget/Acme.Tool with a commit, and no tag matching v.*, is on the history of {head[..7]}.");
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
    public async Task A_full_list_without_a_release_on_the_history_is_reported()
    {
        var head = await this.CommitAsync("first");
        var releases = Enumerable.Range(0, ReleaseBase.ReleaseLimit).Select(x => ($"2.0.{ReleaseBase.ReleaseLimit - x}", "f".PadRight(40, 'f'), true)).ToArray();
        using var server = new FakeServer { ReleasesJson = _ => Page(releases) };
        var (context, _, error) = this.Context(server);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));

        var found = await ReleaseBase.FindAsync(session, "nuget/Acme.Tool", head, null, CancellationToken.None);

        found.Version.Should().BeNull();
        error.ToString().Should().Contain($"vnr: warning: vnr read the newest 1000 releases of nuget/Acme.Tool, and none of them is on the history of {head[..7]}");
    }

    [Test]
    public async Task The_release_base_is_an_older_release_past_many_newer_ones_on_other_branches()
    {
        var release = await this.CommitAsync("1.0.7");
        var head = await this.CommitAsync("a fix");
        var newer = Enumerable.Range(0, ReleaseBase.AncestorQueries + 4).Select(x => ($"2.0.{30 - x}", "f".PadRight(40, 'f'), true));
        using var server = new FakeServer { ReleasesJson = _ => Page([.. newer, ("1.0.7", release, true), ("1.0.6", "e".PadRight(40, 'e'), true)]) };
        var (context, _, _) = this.Context(server);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));

        var found = await ReleaseBase.FindAsync(session, "nuget/Acme.Tool", head, null, CancellationToken.None);

        found.Should().Be(new ReleaseBase.Found("1.0.7", release, "versioneer"));
    }

    [Test]
    public async Task A_branch_off_an_older_release_that_diverged_from_a_newer_one_is_a_hotfix_with_a_patch_step()
    {
        await this.CommitAsync("1.3.0");
        var base10 = await this.CommitAsync("1.3.10");
        var main = await this.CommitAsync("1.3.20");
        await this.GitAsync("checkout", "-q", "-b", "hotfix", base10);
        var head = await this.CommitAsync("the fix");
        using var server = new FakeServer { ReleasesJson = _ => Page(("1.3.20", main, true), ("1.3.10", base10, true)) };
        var (context, _, error) = this.Context(server);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));

        var hotfix = await ReleaseBase.FindAsync(session, "nuget/Acme.Tool", head, null, 10, CancellationToken.None);
        var stepOne = await ReleaseBase.FindAsync(session, "nuget/Acme.Tool", head, null, 1, CancellationToken.None);

        hotfix.Should().Be(new ReleaseBase.Found("1.3.10", base10, "versioneer", true));
        stepOne.Should().Be(new ReleaseBase.Found("1.3.10", base10, "versioneer", false), "with step 1 there is no room for a hotfix");
        error.ToString().Should().Contain($"Hotfix of 1.3.10: 1.3.20 (commit {main[..7]}) continued line 1.3 on another history, which {head[..7]} isn't on")
            .And.Contain("If this build continues the line instead (it is main), prepare it with --hotfix false and bump to a new line, or merge that history first.");
    }

    [Test]
    public async Task A_stale_build_of_an_older_commit_and_a_hotfix_of_its_own_base_are_not_hotfixes()
    {
        await this.CommitAsync("1.3.0");
        var base10 = await this.CommitAsync("1.3.10");
        var stale = await this.CommitAsync("a feature");
        var main = await this.CommitAsync("1.3.20");
        await this.GitAsync("checkout", "-q", "-b", "hotfix", base10);
        var fix = await this.CommitAsync("1.3.11");
        await this.GitAsync("checkout", "-q", "main");
        var head = await this.CommitAsync("after 1.3.20");
        using var server = new FakeServer { ReleasesJson = _ => Page(("1.3.20", main, true), ("1.3.11", fix, true), ("1.3.10", base10, true)) };
        var (context, _, error) = this.Context(server);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));

        using var beforeMain = new FakeServer { ReleasesJson = _ => Page(("1.3.11", fix, true), ("1.3.10", base10, true)) };
        var (beforeContext, _, _) = this.Context(beforeMain);
        using var beforeSession = Session.Create(beforeContext, new ServerOptions(Server, "versioneer.yml"));

        var staleBuild = await ReleaseBase.FindAsync(session, "nuget/Acme.Tool", stale, null, 10, CancellationToken.None);
        var mainBuild = await ReleaseBase.FindAsync(session, "nuget/Acme.Tool", head, null, 10, CancellationToken.None);
        var besideHotfix = await ReleaseBase.FindAsync(beforeSession, "nuget/Acme.Tool", stale, null, 10, CancellationToken.None);

        staleBuild.Should().Be(new ReleaseBase.Found("1.3.10", base10, "versioneer", false));
        error.ToString().Should().Contain($"Not a hotfix: {stale[..7]} is on the history of 1.3.20 (commit {main[..7]}), released after it");
        mainBuild.Should().Be(new ReleaseBase.Found("1.3.20", main, "versioneer", false));
        besideHotfix.Should().Be(new ReleaseBase.Found("1.3.10", base10, "versioneer", false), "1.3.11 is in the room of 1.3.10, so the next ordinary patch (1.3.20) continues above it");
    }

    [Test]
    public async Task A_hotfix_merged_back_is_the_base_of_main_and_tags_show_hotfixes_too()
    {
        await this.CommitAsync("1.3.0");
        var base10 = await this.CommitAsync("1.3.10");
        await this.GitAsync("tag", "-a", "v.1.3.10", "-m", "1.3.10");
        await this.CommitAsync("1.3.20");
        await this.GitAsync("tag", "v.1.3.20");
        await this.GitAsync("checkout", "-q", "-b", "hotfix", base10);
        var fix = await this.CommitAsync("1.3.11");
        await this.GitAsync("tag", "v.1.3.11");
        var hotfixHead = await this.CommitAsync("another fix");
        await this.GitAsync("checkout", "-q", "main");
        await this.GitAsync("merge", "-q", "--no-ff", "-m", "merge the hotfix", "hotfix");
        var merged = await this.GitAsync("rev-parse", "HEAD");
        using var server = new FakeServer();
        var (context, _, _) = this.Context(server);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));

        var onHotfixBranch = await ReleaseBase.FindAsync(session, "nuget/Acme.Tool", hotfixHead, null, 10, CancellationToken.None);
        var onMain = await ReleaseBase.FindAsync(session, "nuget/Acme.Tool", merged, null, 10, CancellationToken.None);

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
        using var server = new FakeServer { ReleasesJson = _ => Page(("1.3.30", Missing, true), ("1.3.20", main, true), ("1.3.10", base10, true)) };
        var (context, _, error) = this.Context(server);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));
        var many = Enumerable.Range(2, ReleaseBase.AncestryBatch + 20).Select(x => ($"1.3.{x * 10}", main)).Prepend(("1.3.20", main));

        var unknown = await ReleaseBase.FindAsync(session, "nuget/Acme.Tool", head, null, 10, CancellationToken.None);
        var manyReleases = await ReleaseBase.IsHotfixAsync(session, "1.3.10", many, 10, head, false, CancellationToken.None);

        unknown.Should().Be(new ReleaseBase.Found("1.3.10", base10, "versioneer", false), "git can't tell whether the build is on the history of 1.3.30, so the server's out-of-order refusal stands");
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
        var main = await this.CommitAsync("1.3.20");
        await this.GitAsync("checkout", "-q", "-b", "hotfix", base10);
        var head = await this.CommitAsync("the fix");
        using var server = new FakeServer { ReleasesJson = _ => Page(("1.3.20", main, true), ("1.3.10", base10, true)), PatchStep = step };
        var (context, _, error) = this.Context(server);
        using var session = Session.Create(context, new ServerOptions(Server, "versioneer.yml"));

        var act = () => Hotfixes.PrereleaseAsync(session, null, _ => Task.FromResult<(string?, string)>((head, "test")), Hotfixes.Parse(option), hotfixBranch, "development", null, CancellationToken.None);

        if (expected == "error")
        {
            await act.Should().ThrowAsync<FormatException>().WithMessage("--hotfix true, but nuget/Acme.Tool counts its patches in steps of 1, which leaves no room for a hotfix (HotfixNotAllowed).*");
            return;
        }

        var found = await act();
        if (expected == "none")
        {
            found.Should().BeNull("nothing is looked up");
        }
        else
        {
            found.Should().Be(new ReleaseBase.Found("1.3.10", base10, "versioneer", true));
        }

        var asksNothing = option == "false" || (option == null && !hotfixBranch);
        server.Requests.Should().Be(asksNothing ? 0 : step == 1 ? 1 : 2, "the package's step is read first; the releases only with a step above 1");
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
    public async Task A_prerelease_on_a_hotfix_branch_previews_the_next_patch_of_its_base_with_next_conclude_and_prepare()
    {
        await this.CommitAsync("1.3.0");
        var base10 = await this.CommitAsync("1.3.10");
        var main = await this.CommitAsync("1.3.20");
        await this.GitAsync("checkout", "-q", "-b", "hotfix", base10);
        await this.CommitAsync("the fix");
        this.WriteStages();
        File.WriteAllText(Path.Combine(this.Directory, "hotfix.json"), """{"schema":1,"stage":"development","versionStage":"dev","buildPromotion":"none","isStable":false,"prefix":"","postfix":"","hotfixBranch":true}""");
        using var server = new FakeServer { ReleasesJson = _ => Page(("1.3.20", main, true), ("1.3.10", base10, true)), PatchStep = 10 };
        var (context, output, error) = this.Context(server);
        var outputs = new[] { ">|lease={Lease}{NL}", ">|baseVersion={BaseVersion}{NL}", ">|baseCommit={BaseCommit}{NL}", ">|hotfix={Hotfix}{NL}" };

        var next = await NextCommand.RunAsync(context, new NextOptions(new ServerOptions(Server, "versioneer.yml"), StageFile: "hotfix.json", OutputFormats: ["{FullVersion} hotfix={Hotfix}{NL}"]), CancellationToken.None);
        var concluded = await ConcludeCommand.RunAsync(context, Conclude("hotfix.json", Leases.None, "success") with { Next = Conclude("hotfix.json", null, null).Next with { Bump = "patch" } }, CancellationToken.None);
        var notHotfix = await ConcludeCommand.RunAsync(context, Conclude("hotfix.json", Leases.None, "success") with { Next = Conclude("hotfix.json", null, null).Next with { Hotfix = "false" } }, CancellationToken.None);
        var prepared = await PrepareCommand.RunAsync(context, new PrepareOptions(new ServerOptions(Server, "versioneer.yml"), "hotfix.json", OutputFormats: outputs, OutputFile: "github_output"), CancellationToken.None);

        next.Should().Be(0, error.ToString());
        concluded.Should().Be(0, error.ToString());
        notHotfix.Should().Be(0, error.ToString());
        prepared.Should().Be(0, error.ToString());
        server.Bodies.Select(x => (x.IsStable, x.HotfixBase, x.HotfixBaseCommit, x.Lease)).Should().Equal((false, "1.3.10", base10, null), (false, "1.3.10", base10, null), (false, null, null, null));
        output.ToString().Should().Contain("1.3.11-dev hotfix=true");
        error.ToString().Should().Contain("Hotfix of 1.3.10: 1.3.20").And.Contain("a hotfix of the release base").And.Contain("--hotfix false: an ordinary prerelease")
            .And.Contain("If this build continues the line instead (it is main), build the prerelease (vnr next or vnr conclude) with --hotfix false, or merge that history first.")
            .And.NotContain("prepare it with --hotfix false", "a prerelease's hotfix is decided by vnr next and vnr conclude, not by vnr prepare");
        File.ReadAllText(Path.Combine(this.Directory, "github_output")).Should().Be($"lease=none{Environment.NewLine}baseVersion=1.3.10{Environment.NewLine}baseCommit={base10}{Environment.NewLine}hotfix=true{Environment.NewLine}");
    }

    [Test]
    public async Task A_prerelease_whose_hotfix_base_only_a_tag_knows_is_an_ordinary_preview_with_a_warning()
    {
        await this.CommitAsync("1.3.0");
        var base10 = await this.CommitAsync("1.3.10");
        await this.GitAsync("tag", "v.1.3.10");
        await this.CommitAsync("1.3.20");
        await this.GitAsync("tag", "v.1.3.20");
        await this.GitAsync("checkout", "-q", "-b", "hotfix", base10);
        await this.CommitAsync("the fix");
        this.WriteStages();
        File.WriteAllText(Path.Combine(this.Directory, "hotfix.json"), """{"schema":1,"stage":"development","versionStage":"dev","buildPromotion":"none","isStable":false,"prefix":"","postfix":"","hotfixBranch":true}""");
        using var server = new FakeServer { ReleasesJson = _ => Page(), PatchStep = 10, UnknownHotfixBase = true };
        var (context, output, error) = this.Context(server);

        var next = await NextCommand.RunAsync(context, new NextOptions(new ServerOptions(Server, "versioneer.yml"), StageFile: "hotfix.json", OutputFormats: ["{FullVersion} hotfix={Hotfix}{NL}"]), CancellationToken.None);

        next.Should().Be(0, error.ToString());
        server.Bodies.Select(x => (x.IsStable, x.HotfixBase, x.HotfixBaseCommit)).Should().Equal((false, "1.3.10", base10));
        output.ToString().Should().Contain("1.2.1-dev hotfix=false");
        error.ToString().Should().Contain("vnr: warning: Not a hotfix preview of 1.3.10: nuget/Acme.Tool has no stable version 1.3.10 on the server, only the release tag, so the prerelease previews an ordinary build. Import the release tags with their commits (vnr import --from git) to preview hotfixes.")
            .And.NotContain("starts a new line");
    }

    [Test]
    public async Task A_stable_stage_ignores_the_hotfix_option_of_next_and_conclude()
    {
        await this.CommitAsync("first");
        this.WriteStages();
        using var server = new FakeServer();
        var (context, _, error) = this.Context(server);

        var code = await ConcludeCommand.RunAsync(context, Conclude("production.json", Guid.NewGuid().ToString(), "success") with { Next = Conclude("production.json", null, null).Next with { Hotfix = "true" } }, CancellationToken.None);

        code.Should().Be(0, error.ToString());
        server.Bodies.Should().ContainSingle().Which.HotfixBase.Should().BeNull();
        error.ToString().Should().Contain("vnr: warning: --hotfix is ignored: production builds stable versions, whose hotfix vnr prepare decides and stores on the lease.");
    }

    [Test]
    public async Task Prepare_on_a_prerelease_stage_writes_lease_none_without_asking_the_server()
    {
        await this.CommitAsync("first");
        this.WriteStages();
        using var server = new FakeServer();
        var (context, output, error) = this.Context(server);

        var code = await PrepareCommand.RunAsync(
            context,
            new PrepareOptions(new ServerOptions(Server, "versioneer.yml"), "development.json", OutputFormats: [">|lease={Lease}{NL}", ">|baseVersion={BaseVersion}{NL}", ">|baseCommit={BaseCommit}{NL}"], OutputFile: "github_output"),
            CancellationToken.None);

        code.Should().Be(0, error.ToString());
        server.Requests.Should().Be(0);
        File.ReadAllText(Path.Combine(this.Directory, "github_output")).Should().Be($"lease=none{Environment.NewLine}baseVersion={Environment.NewLine}baseCommit={Environment.NewLine}");
        output.ToString().Should().BeEmpty();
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
        server.Bodies.Should().BeEmpty();
        output.ToString().Should().BeEmpty();
        error.ToString().Should().Contain("vnr: warning: --job-status 'weird' isn't known; it counts as failure.").And.Contain("The job was cancelled: no version is allocated and the lease is released.")
            .And.Contain("vnr: warning: --lease 'x' is neither a lease ID from vnr prepare nor 'none'.");
    }

    [Test]
    public async Task Conclude_needs_a_lease_for_a_stable_stage_and_none_for_a_prerelease()
    {
        await this.CommitAsync("first");
        this.WriteStages();
        using var server = new FakeServer();
        var (context, output, error) = this.Context(server);

        var empty = () => ConcludeCommand.RunAsync(context, Conclude("production.json", " ", "success"), CancellationToken.None);
        var stableWithoutLease = () => ConcludeCommand.RunAsync(context, Conclude("production.json", Leases.None, "success"), CancellationToken.None);
        var prerelease = await ConcludeCommand.RunAsync(context, Conclude("development.json", Leases.None, "success") with { Next = Conclude("development.json", Leases.None, null).Next with { Bump = "patch" } }, CancellationToken.None);
        var lease = Guid.NewGuid();
        var stable = await ConcludeCommand.RunAsync(context, Conclude("production.json", lease.ToString(), null) with { Next = Conclude("production.json", null, null).Next with { Bump = "patch" } }, CancellationToken.None);

        await empty.Should().ThrowAsync<FormatException>().WithMessage("--lease is empty: *");
        await stableWithoutLease.Should().ThrowAsync<FormatException>().WithMessage("production builds stable versions, which are allocated under the lease vnr prepare takes, but --lease is 'none'. *");
        prerelease.Should().Be(0, error.ToString());
        stable.Should().Be(0, error.ToString());
        server.Bodies.Select(x => (x.Bump, x.IsStable, x.Lease)).Should().Equal((null, false, null), ("patch", true, lease.ToString("D")));
        error.ToString().Should().Contain("Bump: patch from --bump is none on three-part: dev builds prereleases, which never move the line.");
        output.ToString().Should().Contain("1.2.1");
    }

    [Test]
    public async Task A_failed_allocation_with_a_lease_releases_it()
    {
        await this.CommitAsync("first");
        this.WriteStages();
        using var server = new FakeServer { NextProblem = """{"title":"OutOfOrder","status":409,"detail":"Out of order.","code":"OutOfOrder"}""" };
        var (context, _, _) = this.Context(server);
        var lease = Guid.NewGuid().ToString();

        var act = () => ConcludeCommand.RunAsync(context, Conclude("production.json", lease, "success"), CancellationToken.None);

        (await act.Should().ThrowAsync<VersioneerApiException>()).Which.Code.Should().Be("OutOfOrder");
        server.Releases.Should().Equal(lease);
    }

    [Test]
    public async Task Conclude_releases_the_lease_when_it_fails_before_the_allocation()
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

        var invalidBump = () => ConcludeCommand.RunAsync(context, Conclude("production.json", badBump, "success") with { Next = Conclude("production.json", null, null).Next with { Bump = "sideways" } }, CancellationToken.None);
        var missingStageFile = () => ConcludeCommand.RunAsync(context, Conclude("missing.json", noStageFile, "success"), CancellationToken.None);
        var stopped = () => ConcludeCommand.RunAsync(context, Conclude("production.json", cancelled, "success"), cancellation.Token);

        await invalidBump.Should().ThrowAsync<FormatException>().WithMessage("*'sideways' isn't a bump*");
        await missingStageFile.Should().ThrowAsync<FormatException>().WithMessage("The stage file 'missing.json' doesn't exist.*");
        await stopped.Should().ThrowAsync<OperationCanceledException>();
        server.Releases.Should().Equal(badBump, noStageFile, cancelled);
        server.Bodies.Should().BeEmpty();
    }

    [Test]
    public async Task Conclude_ignores_the_analysis_bump_on_a_calendar_scheme()
    {
        await this.CommitAsync("first");
        this.WriteStages();
        File.WriteAllText(Path.Combine(this.Directory, "versioneer.yml"), "package: nuget/Acme.Tool\nscheme: calendar:YYYY.MM.N\nstages:\n  production: {}\n");
        using var server = new FakeServer();
        var (context, _, error) = this.Context(server);
        var lease = Guid.NewGuid();

        var code = await ConcludeCommand.RunAsync(context, Conclude("production.json", lease.ToString(), "success") with { Next = Conclude("production.json", null, null).Next with { Bump = "patch" } }, CancellationToken.None);

        code.Should().Be(0, error.ToString());
        server.Bodies.Select(x => (x.Bump, x.Lease)).Should().Equal((null, lease.ToString("D")));
        server.Releases.Should().BeEmpty();
        error.ToString().Should().Contain("Bump: patch from --bump is ignored on calendar:YYYY.MM.N: the line follows the date.");
    }

    [Test]
    public async Task Lease_less_stable_requests_wait_while_another_run_holds_the_lease()
    {
        await this.CommitAsync("first");
        using var server = new FakeServer { LeaseHeldTimes = 2 };
        var waits = new List<TimeSpan>();
        var (context, _, error) = this.Context(server);
        context = new CommandContext { Out = context.Out, Error = context.Error, Environment = context.Environment, WorkingDirectory = context.WorkingDirectory, Handler = server, Delay = (x, _) => Record(waits, x) };

        await VersionCommands.RecordAsync(context, new RecordOptions(new ServerOptions(Server, "versioneer.yml"), "1.4.0"), CancellationToken.None);
        await NextCommand.RunAsync(context, Options(), CancellationToken.None);
        var tooLong = new FakeServer { LeaseHeldTimes = 1000 };
        var (impatient, _, _) = this.Context(tooLong);
        var giveUp = () => VersionCommands.RecordAsync(impatient, new RecordOptions(new ServerOptions(Server, "versioneer.yml"), "1.4.0"), CancellationToken.None);

        waits.Should().Equal(TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(7));
        server.Records.Should().HaveCount(3);
        error.ToString().Should().Contain("Another run holds the lease. Retrying in 7 s.");
        (await giveUp.Should().ThrowAsync<VersioneerApiException>()).Which.Code.Should().Be("LeaseHeld");
        tooLong.Dispose();
    }

    private static NextOptions Options() => new(new ServerOptions(Server, "versioneer.yml"), Stage: "production");

    private static Task Record(List<TimeSpan> waits, TimeSpan wait)
    {
        waits.Add(wait);
        return Task.CompletedTask;
    }

    private static ConcludeOptions Conclude(string stageFile, string? lease, string? jobStatus) =>
        new(new NextOptions(new ServerOptions(Server, "versioneer.yml"), StageFile: stageFile), lease, jobStatus);

    private static string Page(params (string Version, string Commit, bool Seen)[] releases) =>
        JsonSerializer.Serialize(
            new VersionPage(
                [.. releases.Select((x, i) => new VersionEntry(i + 1, x.Version, x.Version, x.Version[..x.Version.LastIndexOf('.')], "production", "None", "allocated", null, DateTime.UnixEpoch, x.Commit, x.Seen, i + 1))],
                null,
                false),
            ClientJsonContext.Default.VersionPage);

    private void WriteStages()
    {
        File.WriteAllText(Path.Combine(this.Directory, "versioneer.yml"), "package: nuget/Acme.Tool\nscheme: three-part\nstages:\n  production: {}\n  dev: { prerelease: \"u{DateTime}-{Stage}\" }\n");
        File.WriteAllText(Path.Combine(this.Directory, "production.json"), """{"schema":1,"stage":"production","versionStage":"","buildPromotion":"none","isStable":true,"prefix":"","postfix":""}""");
        File.WriteAllText(Path.Combine(this.Directory, "development.json"), """{"schema":1,"stage":"development","versionStage":"dev","buildPromotion":"none","isStable":false,"prefix":"","postfix":""}""");
    }

    private async Task<string> CommitAsync(string message)
    {
        await this.GitAsync("commit", "-q", "--allow-empty", "-m", message);
        return await this.GitAsync("rev-parse", "HEAD");
    }

    private async Task<string> GitAsync(params string[] arguments)
    {
        // A scratch repository: its own identity, and no signing that the machine's configuration might ask for.
        var (exitCode, output, error) = await Git.RunAsync(
            this.Directory,
            CancellationToken.None,
            ["-c", "user.name=vnr", "-c", "user.email=vnr@example.com", "-c", "commit.gpgsign=false", "-c", "tag.gpgsign=false", .. arguments]);
        exitCode.Should().Be(0, error);
        return output.Trim();
    }

    private (CommandContext Context, StringWriter Output, StringWriter Error) Context(HttpMessageHandler handler, params (string Name, string Value)[] extra)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GITHUB_ACTIONS"] = "true",
            ["GITHUB_REF"] = "refs/heads/main",
            ["GITHUB_RUN_ID"] = "1",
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
            WorkingDirectory = this.Directory,
            Handler = handler,
            Delay = (_, _) => Task.CompletedTask,
        };
        return (context, output, error);
    }

    /// <summary>
    /// Lists releases (404 for an unknown package without <see cref="ReleasesJson"/>), answers the package's settings
    /// with <see cref="PatchStep"/> (404 without it), <c>versions:next</c> with 1.2.1, a hotfix preview with its base's
    /// next patch (or <see cref="NextProblem"/>; a patch bump is rejected as three-part's server does with
    /// <see cref="RejectPatch"/>), <c>versions:record</c> with 1.4.0, both after <see cref="LeaseHeldTimes"/>
    /// <c>LeaseHeld</c> answers, and lease releases with 204.
    /// </summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        private int leaseHeld;

        public Func<int, string>? ReleasesJson { get; init; }

        public int LeaseHeldTimes { get; init; }

        public string? NextProblem { get; init; }

        public int Lists { get; private set; }

        public int Requests { get; private set; }

        public bool RejectPatch { get; init; }

        public int? PatchStep { get; init; }

        public bool UnknownHotfixBase { get; init; }

        public List<NextVersionBody> Bodies { get; } = [];

        public List<string?> Records { get; } = [];

        public List<string> Releases { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Requests++;
            if (request.Method == HttpMethod.Delete)
            {
                this.Releases.Add(request.RequestUri!.AbsolutePath[(request.RequestUri.AbsolutePath.LastIndexOf('/') + 1)..]);
                return new HttpResponseMessage(HttpStatusCode.NoContent) { RequestMessage = request };
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == PackagePath)
            {
                return this.PatchStep is { } step
                    ? Answer(request, HttpStatusCode.OK, $$"""{"ecosystem":"nuget","name":"Acme.Tool","scheme":"three-part","bumps":["minor","major"],"manualLine":true,"currentLine":"1.3","isPrivate":false,"stableAllocationsPerHour":10,"createdAt":"2026-12-19T00:00:00Z","patchStep":{{step}}}""")
                    : Answer(request, HttpStatusCode.NotFound, """{"title":"PackageNotFound","status":404,"detail":"nuget/Acme.Tool doesn't exist.","code":"PackageNotFound"}""");
            }

            if (request.Method == HttpMethod.Get)
            {
                request.RequestUri!.PathAndQuery.Should().Be(ReleasesPath);
                this.Lists++;
                return this.ReleasesJson == null
                    ? Answer(request, HttpStatusCode.NotFound, """{"title":"PackageNotFound","status":404,"detail":"nuget/Acme.Tool doesn't exist.","code":"PackageNotFound"}""")
                    : Answer(request, HttpStatusCode.OK, this.ReleasesJson(this.Lists));
            }

            var isRecord = request.RequestUri!.AbsolutePath == "/v1/packages/nuget/Acme.Tool/versions:record";
            if (isRecord)
            {
                this.Records.Add(JsonSerializer.Deserialize(await request.Content!.ReadAsStringAsync(cancellationToken), ClientJsonContext.Default.RecordVersionBody)!.Commit);
            }
            else
            {
                request.RequestUri!.AbsolutePath.Should().Be("/v1/packages/nuget/Acme.Tool/versions:next");
                this.Bodies.Add(JsonSerializer.Deserialize(await request.Content!.ReadAsStringAsync(cancellationToken), ClientJsonContext.Default.NextVersionBody)!);
            }

            if (this.leaseHeld < this.LeaseHeldTimes)
            {
                this.leaseHeld++;
                var held = Answer(request, HttpStatusCode.Conflict, """{"title":"LeaseHeld","status":409,"detail":"Another run holds the lease.","code":"LeaseHeld"}""");
                held.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
                return held;
            }

            if (isRecord)
            {
                return Answer(request, HttpStatusCode.OK, """{"version":"1.4.0","fullVersion":"1.4.0","scheme":"three-part","line":"1.4","currentLine":"1.4","allocated":true,"reused":false,"lineMoved":true}""");
            }

            if (this.NextProblem != null)
            {
                return Answer(request, HttpStatusCode.Conflict, this.NextProblem);
            }

            if (this.RejectPatch && this.Bodies[^1].Bump == "patch")
            {
                return Answer(request, HttpStatusCode.Conflict, """{"title":"OperationNotSupportedForScheme","status":409,"detail":"A patch bump needs the four-part scheme.","code":"OperationNotSupportedForScheme"}""");
            }

            var stable = this.Bodies[^1].IsStable;
            if (this.Bodies[^1].HotfixBase is { } hotfixBase && !this.UnknownHotfixBase)
            {
                var parsed = NuGet.Versioning.NuGetVersion.Parse(hotfixBase);
                var preview = $"{parsed.Major}.{parsed.Minor}.{parsed.Patch + 1}";
                return Answer(request, HttpStatusCode.OK, $$"""{"version":"{{preview}}","fullVersion":"{{preview}}-dev","scheme":"three-part","line":"1.3","currentLine":"1.3","allocated":false,"reused":false,"lineMoved":false,"hotfix":true}""");
            }

            return Answer(request, HttpStatusCode.OK, $$"""{"version":"1.2.1","fullVersion":"1.2.1{{(stable ? string.Empty : "-dev")}}","scheme":"three-part","line":"1.2","currentLine":"1.2","allocated":{{(stable ? "true" : "false")}},"reused":false,"lineMoved":false}""");
        }

        private static HttpResponseMessage Answer(HttpRequestMessage request, HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json"), RequestMessage = request };
    }
}
