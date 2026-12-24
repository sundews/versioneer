// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TagCommandsTests.cs" company="Sundews">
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
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using NuGet.Versioning;
using TUnit.Core;
using Versioneer.Client.Commands;
using Versioneer.Client.ReleaseStore;

/// <summary>
/// The <c>vnr tag</c> tools against a local bare remote: <c>ci</c> is the clone that reserved and released, <c>dev</c> a
/// developer's clone that only knows what it was cloned with.
/// </summary>
public sealed class TagCommandsTests
{
    private const string Run7 = "github.com/acme/Acme.Tool/7";
    private const string Pending = "refs/versioneer/pending/";
    private const string Feed = "https://feed.example/v3/index.json";
    private const string AllRefs = "--format=%(refname) %(objectname)";
    private static readonly DateTime Now = new(2026, 12, 26, 10, 20, 30, DateTimeKind.Utc);

    private TestRepositories? repositories;
    private string? remote;
    private string? ci;
    private string? dev;
    private string? commit;

    private TestRepositories Repositories => this.repositories!;

    private string Remote => this.remote!;

    private string Ci => this.ci!;

    private string Dev => this.dev!;

    private string Commit => this.commit!;

    [Before(Test)]
    public async Task CreateRepositoriesAsync()
    {
        this.repositories = TestRepositories.Create("vnr-tag-");
        this.remote = await this.Repositories.CreateBareAsync();
        this.ci = await this.Repositories.CloneAsync(this.Remote, "ci");
        this.commit = await this.Repositories.CommitAsync(this.Ci, "first");
        await this.Repositories.GitAsync(this.Ci, "push", "-q", "origin", "HEAD:refs/heads/main");
        this.dev = await this.Repositories.CloneAsync(this.Remote, "dev");
        File.WriteAllText(Path.Combine(this.Dev, "versioneer.yml"), "package: nuget/Acme.Tool\n");
    }

    [After(Test)]
    public void DeleteRepositories()
    {
        this.repositories?.Dispose();
        this.repositories = null;
    }

    [Test]
    public async Task List_shows_the_remotes_tags_and_markers_and_changes_no_local_ref()
    {
        await this.ReleaseAsync("1.3.0", daysOld: 40);
        await this.ReserveAsync("1.4.0", daysOld: 3);
        var side = await this.CommitOnRemoteAsync("side");
        await this.Repositories.GitAsync(this.Ci, "push", "-q", "origin", $"{side}:refs/tags/v.2.0.0");
        await this.Repositories.GitAsync(this.Dev, "config", "--add", "remote.origin.fetch", $"+{Pending}*:{Pending}*");
        await this.Repositories.TagAsync(this.Dev, "v.9.9.9");
        var before = await this.Repositories.GitAsync(this.Dev, "for-each-ref", AllRefs);
        var (context, output, error) = this.Context();

        var code = await TagCommands.ListAsync(context, new TagListOptions(new ServerOptions()), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Select(x => string.Join(' ', x.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        var time = DateTimeOffset.Parse(await this.Repositories.GitAsync(this.Ci, "log", "-1", "--format=%cI", side), System.Globalization.CultureInfo.InvariantCulture);
        lines.Should().Equal(
            "VERSION STATE COMMIT AGE ON HEAD RUN",
            $"2.0.0 released {side[..7]} {TagCommands.Age(time, Now)} no -",
            $"1.4.0 pending {this.Commit[..7]} 3 d yes {Run7} attempt 1",
            $"1.3.0 released {this.Commit[..7]} 40 d yes {Run7} attempt 1");
        error.ToString().Should().Contain("2 release tags and 1 pending marker matching v.* on origin.");
        (await this.Repositories.GitAsync(this.Dev, "for-each-ref", AllRefs)).Should().Be(before);
        File.Exists(Path.Combine(this.Dev, ".git", "FETCH_HEAD")).Should().BeFalse("the clone never fetched");
    }

    [Test]
    public async Task List_limits_the_release_tags_but_never_the_markers_and_writes_formats_per_entry()
    {
        await this.ReleaseAsync("1.0.0", 40);
        await this.ReserveAsync("1.0.1", 30);
        await this.ReleaseAsync("1.1.0", 20);
        var (context, output, error) = this.Context();

        await TagCommands.ListAsync(context, new TagListOptions(new ServerOptions(), Count: "1", OutputFormats: ["{Version} {State} {Tag} {OnHead} {Created} {Stage}{NL}"]), CancellationToken.None);

        output.ToString().Should().Be($"1.1.0 released v.1.1.0 true 2026-12-06T10:20:30Z production{Environment.NewLine}1.0.1 pending v.1.0.1 true 2026-11-26T10:20:30Z production{Environment.NewLine}");
        error.ToString().Should().Contain("1 lower release tag isn't shown (--count 0 shows all)");
        var invalid = () => TagCommands.ListAsync(context, new TagListOptions(new ServerOptions(), Count: "-1"), CancellationToken.None);
        await invalid.Should().ThrowAsync<FormatException>().WithMessage("--count '-1' isn't a number*");
    }

    [Test]
    public async Task List_offline_reads_the_clone_only_and_a_shallow_clone_cant_tell_what_is_on_head()
    {
        await this.ReleaseAsync("1.0.0", 1);
        var (offline, output, error) = this.Context();
        await TagCommands.ListAsync(offline, new TagListOptions(new ServerOptions(), Offline: true), CancellationToken.None);
        output.ToString().Should().BeEmpty();
        error.ToString().Should().Contain("0 release tags and 0 pending markers matching v.* in the clone (--offline).");

        await this.CommitOnRemoteAsync("main");
        var shallow = this.Repositories.PathOf("shallow");
        await this.Repositories.GitAsync(this.Repositories.Root, "clone", "-q", "--depth", "1", new Uri(this.Remote).AbsoluteUri, shallow);
        var (context, shallowOutput, shallowError) = this.Context(shallow);

        var code = await TagCommands.ListAsync(context, new TagListOptions(new ServerOptions(), OutputFormats: ["{Version}:{OnHead};"]), CancellationToken.None);

        code.Should().Be(0, shallowError.ToString());
        shallowOutput.ToString().Should().Be("1.0.0:;");
    }

    [Test]
    public async Task Fetch_makes_the_local_refs_the_remotes_and_says_how_to_bring_a_deleted_tag_back()
    {
        await this.ReleaseAsync("1.3.0", 1);
        await this.ReserveAsync("1.4.0", 1);
        await this.Repositories.TagAsync(this.Dev, "v.9.9.9");
        await this.Repositories.TagAsync(this.Dev, "v.9.9.9-beta");
        await this.Repositories.TagAsync(this.Dev, "v.1.3.0");
        await this.Repositories.TagAsync(this.Dev, "mine");
        await this.Repositories.GitAsync(this.Dev, "update-ref", Pending + "v.1.0.0", "HEAD");
        var (context, output, error) = this.Context();

        var code = await TagCommands.FetchAsync(context, new TagOptions(new ServerOptions()), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Should().Equal(
            $"new      {Pending}v.1.4.0",
            $"changed  v.1.3.0 (it was {this.Commit})",
            $"deleted  v.9.9.9 (not on origin; bring it back: git update-ref refs/tags/v.9.9.9 {this.Commit})",
            $"deleted  v.9.9.9-beta (not on origin; bring it back: git update-ref refs/tags/v.9.9.9-beta {this.Commit})",
            $"deleted  {Pending}v.1.0.0");
        error.ToString().Should().Contain("are those of origin: 1 tag, 1 marker.");
        (await this.Repositories.GitAsync(this.Dev, "tag", "-l")).Split('\n').Select(x => x.Trim()).Should().Equal("mine", "v.1.3.0");
    }

    [Test]
    public async Task Create_makes_an_annotated_tag_once_and_never_moves_it()
    {
        var (context, _, error) = this.Context();

        (await TagCommands.CreateAsync(context, new TagCreateOptions(new ServerOptions(), "1.3.1.0+sha.1"), CancellationToken.None)).Should().Be(0, error.ToString());
        (await TagCommands.CreateAsync(context, new TagCreateOptions(new ServerOptions(), "1.3.1"), CancellationToken.None)).Should().Be(0, error.ToString());

        error.ToString().Should().Contain($"on origin at {this.Commit[..7]}: 1.3.1 counts as released. To undo it: git push origin :refs/tags/v.1.3.1").And.Contain("v.1.3.1 is on origin at").And.Contain("already: nothing to do.");
        (await this.Repositories.GitAsync(this.Remote, "for-each-ref", "--format=%(refname) %(objecttype) %(contents)")).Should().StartWith("refs/heads/main commit").And.EndWith("refs/tags/v.1.3.1 tag 1.3.1");
        (await this.Repositories.GitAsync(this.Dev, "rev-parse", "v.1.3.1^{commit}")).Should().Be(this.Commit);

        await this.Repositories.CommitAsync(this.Dev, "later");
        var moved = () => TagCommands.CreateAsync(context, new TagCreateOptions(new ServerOptions(), "1.3.1"), CancellationToken.None);
        await moved.Should().ThrowAsync<FormatException>().WithMessage($"v.1.3.1 is on origin already, at {this.Commit[..7]} and not at *: release tags are never moved.");
    }

    [Test]
    public async Task Create_refuses_a_reserved_version_a_prerelease_an_unknown_commit_and_a_different_local_tag()
    {
        await this.ReserveAsync("1.4.0", 1);
        await this.Repositories.TagAsync(this.Dev, "v.1.5.0");
        await this.Repositories.TagAsync(this.Dev, "old-1.6.0");
        await this.Repositories.CommitAsync(this.Dev, "later");
        var (context, _, error) = this.Context();
        Func<Task> Create(string version, string? at = null) => () => TagCommands.CreateAsync(context, new TagCreateOptions(new ServerOptions(), version, at), CancellationToken.None);

        await Create("1.4.0").Should().ThrowAsync<FormatException>().WithMessage($"A run has reserved 1.4.0 ({Pending}v.1.4.0 on origin)*");
        await Create("1.4.0-rc.1").Should().ThrowAsync<FormatException>().WithMessage("The version 1.4.0-rc.1 is a prerelease*");
        await Create("one").Should().ThrowAsync<FormatException>().WithMessage("The version 'one' isn't a version*");
        await Create("1.7.0", "nowhere").Should().ThrowAsync<FormatException>().WithMessage("--commit 'nowhere' isn't a commit of this repository.");
        await Create("1.5.0").Should().ThrowAsync<FormatException>().WithMessage($"This clone has its own v.1.5.0, at {this.Commit[..7]} and not at *git tag -d v.1.5.0");
        await Create("1.6.0", "old-1.6.0")();

        error.ToString().Should().Contain($"Created v.1.6.0 (").And.Contain($"at {this.Commit[..7]}");
        (await this.RemoteRefsAsync()).Should().Equal("refs/tags/v.1.6.0", $"{Pending}v.1.4.0");
    }

    [Test]
    public async Task Prune_only_says_what_it_would_do_until_it_is_told_to_apply()
    {
        await this.ReserveAsync("1.1.0", 30);
        await this.ReserveAsync("1.2.0", 30);
        await this.ReserveAsync("1.3.0", 6);
        await this.LeaveMarkerAsync("1.0.0");
        var feed = new FakeFeed { ["acme.tool"] = """{"versions":["1.0.0","1.1.0"]}""" };
        var (context, output, error) = this.Context(handler: feed);

        (await TagPruneCommand.RunAsync(context, new TagPruneOptions(new ServerOptions(), Feed: Feed), CancellationToken.None)).Should().Be(0, error.ToString());

        string[] decisions =
        [
            $"1.3.0  keep: it is 6 d old, less than 7 days (--older-than), so its run may still publish it (run {Run7})",
            $"1.2.0  delete: not published: feed.example has no 1.2.0 of Acme.Tool (run {Run7})",
            $"1.1.0  complete: published: feed.example has 1.1.0 of Acme.Tool (run {Run7})",
            $"1.0.0  delete: it is released (v.1.0.0), and the marker is a leftover (run {Run7})",
        ];
        output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Should().Equal(decisions);
        error.ToString().Should().Contain("Dry run: --apply completes 1 marker and deletes 2 markers.");
        (await this.RemoteRefsAsync()).Should().Equal("refs/tags/v.1.0.0", $"{Pending}v.1.0.0", $"{Pending}v.1.1.0", $"{Pending}v.1.2.0", $"{Pending}v.1.3.0");

        var (apply, applied, applyError) = this.Context(handler: feed);
        (await TagPruneCommand.RunAsync(apply, new TagPruneOptions(new ServerOptions(), Feed: Feed, Apply: true), CancellationToken.None)).Should().Be(0, applyError.ToString());

        applied.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Should().Equal(decisions);
        (await this.RemoteRefsAsync()).Should().Equal("refs/tags/v.1.0.0", "refs/tags/v.1.1.0", $"{Pending}v.1.3.0");
        (await this.Repositories.GitAsync(this.Remote, "for-each-ref", "--format=%(contents)", "refs/tags/v.1.1.0")).Should().Contain($"Versioneer-Run: {Run7}");
        applyError.ToString().Should().Contain($"To bring it back: git push origin ").And.NotContain("Dry run");
    }

    [Test]
    public async Task Prune_without_a_feed_settles_only_leftovers()
    {
        await this.ReserveAsync("1.1.0", 30);
        await this.LeaveMarkerAsync("1.0.0");
        var (context, output, error) = this.Context();

        (await TagPruneCommand.RunAsync(context, new TagPruneOptions(new ServerOptions(), Apply: true), CancellationToken.None)).Should().Be(0, error.ToString());

        output.ToString().Should().Contain("1.1.0  keep: without --feed vnr can't tell whether it was published");
        error.ToString().Should().Contain("Pass --feed").And.Contain($"git push origin :{Pending}v.<version>");
        (await this.RemoteRefsAsync()).Should().Equal("refs/tags/v.1.0.0", $"{Pending}v.1.1.0");
    }

    [Test]
    public async Task Prune_keeps_what_the_feed_cant_prove()
    {
        await this.ReserveAsync("1.1.0", 30);
        var partly = new FakeFeed { ["acme.tool"] = """{"versions":["1.1.0"]}""", ["acme.core"] = """{"versions":["1.0.0"]}""" };
        var unknown = new FakeFeed { ["acme.tool"] = """{"versions":["1.0.0"]}""", ["acme.core"] = """{"versions":[]}""" };

        (await this.PruneAsync(partly, "nuget/Acme.Tool", "nuget/Acme.Core")).Should().Contain("keep: partly published: feed.example has 1.1.0 of Acme.Tool, but not of Acme.Core; publish the rest or complete it by hand");
        (await this.PruneAsync(unknown, "nuget/Acme.Tool", "nuget/Acme.Core")).Should().Contain("keep: feed.example doesn't know Acme.Core at all: is it the right feed and package?");
        (await this.RemoteRefsAsync()).Should().Equal($"{Pending}v.1.1.0");
    }

    [Test]
    public async Task Prune_of_a_version_completes_a_young_marker_but_deletes_it_only_with_older_than_0()
    {
        await this.ReserveAsync("1.1.0", 0);
        await this.ReserveAsync("1.2.0", 0);
        await this.ReserveAsync("1.3.0", 30);
        async Task<string> PruneAsync(string version, string? olderThan = null)
        {
            var (context, output, error) = this.Context(handler: new FakeFeed { ["acme.tool"] = """{"versions":["1.1.0"]}""" });
            (await TagPruneCommand.RunAsync(context, new TagPruneOptions(new ServerOptions(), Feed: Feed, Version: version, OlderThan: olderThan, Apply: true), CancellationToken.None)).Should().Be(0, error.ToString());
            error.ToString().Should().Contain("Only Acme.Tool was looked up");
            return output.ToString();
        }

        (await PruneAsync("1.1.0")).Should().StartWith("1.1.0  complete:");
        (await PruneAsync("1.2.0")).Should().StartWith("1.2.0  keep: not published: feed.example has no 1.2.0 of Acme.Tool, but it is 0 min old, less than 7 days (--older-than)").And.Contain("--older-than 0 deletes it anyway");
        (await this.RemoteRefsAsync()).Should().Equal("refs/tags/v.1.1.0", $"{Pending}v.1.2.0", $"{Pending}v.1.3.0");
        (await PruneAsync("1.2.0", "0")).Should().StartWith("1.2.0  delete:");
        (await this.RemoteRefsAsync()).Should().Equal("refs/tags/v.1.1.0", $"{Pending}v.1.3.0");
    }

    [Test]
    public async Task Prune_doesnt_take_a_prerelease_on_the_feed_for_the_stable_version()
    {
        await this.ReserveAsync("1.3.20", 30);

        var output = await this.PruneAsync(new FakeFeed { ["acme.tool"] = """{"versions":["1.3.10","1.3.20-u20261101-092513-ci"]}""" }, "nuget/Acme.Tool");

        output.Should().StartWith("1.3.20  delete: not published");
    }

    [Test]
    public async Task Nothing_but_the_named_refs_is_pushed_with_push_followTags()
    {
        await this.Repositories.GitAsync(this.Dev, "config", "push.followTags", "true");
        await this.Repositories.TagAsync(this.Dev, "v.9.9.9", "not released");
        await this.ReserveAsync("1.1.0", 30);
        await this.ReserveAsync("1.2.0", 30);
        var (context, _, error) = this.Context(handler: new FakeFeed { ["acme.tool"] = """{"versions":["1.1.0"]}""" });

        (await TagCommands.CreateAsync(context, new TagCreateOptions(new ServerOptions(), "1.0.0"), CancellationToken.None)).Should().Be(0, error.ToString());
        (await TagPruneCommand.RunAsync(context, new TagPruneOptions(new ServerOptions(), Feed: Feed, Apply: true), CancellationToken.None)).Should().Be(0, error.ToString());

        (await this.RemoteRefsAsync()).Should().Equal("refs/tags/v.1.0.0", "refs/tags/v.1.1.0");
    }

    [Test]
    public async Task Reading_a_remote_by_URL_leaves_local_tags_alone_whatever_the_prune_settings()
    {
        await this.ReleaseAsync("1.0.0", 1);
        foreach (var setting in new[] { "fetch.prune", "fetch.pruneTags" })
        {
            await this.Repositories.GitAsync(this.Dev, "config", setting, "true");
        }

        await this.Repositories.TagAsync(this.Dev, "private");
        await this.Repositories.TagAsync(this.Dev, "v.9.9.9");
        var before = await this.Repositories.GitAsync(this.Dev, "for-each-ref", AllRefs);
        var (context, output, error) = this.Context();

        (await TagCommands.ListAsync(context, new TagListOptions(new ServerOptions(), Remote: new Uri(this.Remote).AbsoluteUri), CancellationToken.None)).Should().Be(0, error.ToString());

        output.ToString().Should().Contain("1.0.0");
        (await this.Repositories.GitAsync(this.Dev, "for-each-ref", AllRefs)).Should().Be(before);
    }

    [Test]
    public async Task Create_pushes_the_annotated_tag_the_clone_already_has()
    {
        await this.Repositories.TagAsync(this.Dev, "v.5.0.0", "My notes");
        var local = await this.Repositories.GitAsync(this.Dev, "rev-parse", "v.5.0.0");
        var (context, _, error) = this.Context();

        (await TagCommands.CreateAsync(context, new TagCreateOptions(new ServerOptions(), "5.0.0"), CancellationToken.None)).Should().Be(0, error.ToString());

        (await this.Repositories.GitAsync(this.Remote, "rev-parse", "v.5.0.0")).Should().Be(local);
        (await this.Repositories.GitAsync(this.Dev, "rev-parse", "v.5.0.0")).Should().Be(local);
    }

    [Test]
    public async Task Fetch_says_what_it_deleted_even_when_git_fails_after_it()
    {
        await this.ReleaseAsync("1.0.0", 1);
        await this.Repositories.TagAsync(this.Dev, "v.8.8.8");
        File.WriteAllText(Path.Combine(this.Dev, ".git", "refs", "tags", "v.1.0.0.lock"), string.Empty);
        var (context, output, _) = this.Context();

        var fetch = () => TagCommands.FetchAsync(context, new TagOptions(new ServerOptions()), CancellationToken.None);

        await fetch.Should().ThrowAsync<ReleaseStoreException>();
        output.ToString().Should().Contain($"deleted  v.8.8.8 (not on origin; bring it back: git update-ref refs/tags/v.8.8.8 {this.Commit})");
    }

    [Test]
    public void Suggested_commands_keep_the_options_and_messages_hide_credentials()
    {
        ReleaseNaming.Create(null, null, "https://me:secret@host.example/a.git").RemoteName.Should().Be("https://***@host.example/a.git");
        ReleaseNaming.Create(null, null, "https://token@host.example/a@b.git").RemoteName.Should().NotContain("token");
        ReleaseNaming.Create(null, null, "https://host.example/a@b.git").RemoteName.Should().Be("https://host.example/a@b.git");
        ReleaseNaming.Create(null, null, "git@host.example:a.git").RemoteName.Should().Be("git@host.example:a.git");
        TagCommands.OptionsText(new TagOptions(new ServerOptions())).Should().BeEmpty();
        TagCommands.OptionsText(new TagOptions(new ServerOptions(ConfigPath: "my.yml"), "https://me:secret@host.example/a.git", "Unit/v.*")).Should().Be(" --remote \"https://***@host.example/a.git\" --tag-pattern \"Unit/v.*\" --config \"my.yml\"");
    }

    [Test]
    public async Task Prune_keeps_a_marker_of_unknown_age_and_two_markers_at_different_commits()
    {
        await this.Repositories.GitAsync(this.Ci, "push", "-q", "origin", $"{this.Commit}:{Pending}v.1.0.0");
        await this.ReserveAsync("1.1.0", 30);
        var other = await this.CommitOnRemoteAsync("side");
        await this.Repositories.GitAsync(this.Ci, "tag", "-a", "-m", "rival", "v.1.1.0.0", other);
        await this.Repositories.GitAsync(this.Ci, "push", "-q", "origin", $"refs/tags/v.1.1.0.0:{Pending}v.1.1.0.0");

        var output = await this.PruneAsync(new FakeFeed { ["acme.tool"] = """{"versions":["1.1.0"]}""" }, "nuget/Acme.Tool");

        output.Should().Contain("1.0.0  keep: its age is unknown").And.Contain($"1.1.0  keep: {Pending}v.1.1.0 is at {this.Commit[..7]} and {Pending}v.1.1.0.0 at {other[..7]}: find out");
        (await this.RemoteRefsAsync()).Should().HaveCount(3);
    }

    [Test]
    public async Task Check_suggests_commands_for_the_tags_it_checked()
    {
        await this.Repositories.TagAsync(this.Dev, "Unit/v.3.0.0");
        var (context, output, _) = this.Context();

        (await TagCheckCommand.RunAsync(context, new TagCheckOptions(new ServerOptions(), TagPattern: "Unit/v.*"), CancellationToken.None)).Should().Be(0);

        output.ToString().Should().Contain("vnr tag fetch --tag-pattern \"Unit/v.*\" deletes it here): Unit/v.3.0.0.");
    }

    [Test]
    public async Task A_mirror_clone_can_push_and_a_partial_clone_can_be_read()
    {
        await this.ReleaseAsync("1.0.0", 1);
        await this.Repositories.GitAsync(this.Remote, "config", "uploadpack.allowFilter", "true");
        var partial = this.Repositories.PathOf("partial");
        await this.Repositories.GitAsync(this.Repositories.Root, "clone", "-q", "--no-tags", "--filter=blob:none", new Uri(this.Remote).AbsoluteUri, partial);
        await this.Repositories.GitAsync(this.Dev, "config", "remote.origin.mirror", "true");
        var (list, output, listError) = this.Context(partial);
        var (create, _, createError) = this.Context();

        (await TagCommands.ListAsync(list, new TagListOptions(new ServerOptions(), OutputFormats: ["{Version} {Run}"]), CancellationToken.None)).Should().Be(0, listError.ToString());
        (await TagCommands.CreateAsync(create, new TagCreateOptions(new ServerOptions(), "2.0.0"), CancellationToken.None)).Should().Be(0, createError.ToString());

        output.ToString().Should().Be($"1.0.0 {Run7}");
        (await this.RemoteRefsAsync()).Should().Equal("refs/tags/v.1.0.0", "refs/tags/v.2.0.0");
    }

    [Test]
    public async Task Prune_changes_nothing_when_the_feed_fails()
    {
        await this.ReserveAsync("1.1.0", 30);
        await this.LeaveMarkerAsync("1.0.0");
        Func<Task> Prune(FakeFeed feed, string url = Feed) => () => TagPruneCommand.RunAsync(this.Context(handler: feed).Context, new TagPruneOptions(new ServerOptions(), Feed: url, Apply: true), CancellationToken.None);

        await Prune(new FakeFeed { Status = HttpStatusCode.Unauthorized }).Should().ThrowAsync<IOException>().WithMessage("The feed refused *(401): vnr doesn't sign in to feeds*");
        await Prune(new FakeFeed { Status = HttpStatusCode.InternalServerError }).Should().ThrowAsync<IOException>().WithMessage("The feed answered * with 500.");
        await Prune(new FakeFeed { Status = HttpStatusCode.NotFound }).Should().ThrowAsync<IOException>().WithMessage("There is no feed at * (404).");
        await Prune(new FakeFeed { ["acme.tool"] = "<html>" }).Should().ThrowAsync<IOException>().WithMessage("*isn't JSON*");
        await Prune(new FakeFeed { ["acme.tool"] = "{}" }).Should().ThrowAsync<IOException>().WithMessage("*lists no versions.");
        await Prune(new FakeFeed { Index = "{}" }).Should().ThrowAsync<IOException>().WithMessage("*isn't the service index of a NuGet v3 feed*");
        await Prune(new FakeFeed(), "D:/packages").Should().ThrowAsync<FormatException>().WithMessage("--feed 'D:/packages' isn't the URL*");
        var secret = await Prune(new FakeFeed(), "https://me:secret@feed.example/index.json").Should().ThrowAsync<FormatException>();
        secret.Which.Message.Should().NotContain("secret");
        (await this.RemoteRefsAsync()).Should().HaveCount(3);
    }

    [Test]
    public async Task Check_finds_contradictions_ignored_refs_and_local_differences()
    {
        await this.ReleaseAsync("1.0.0", 30);
        await this.LeaveMarkerAsync("1.1.0");
        var other = await this.CommitOnRemoteAsync("side");
        foreach (var name in new[] { "v.1.0.0.0", "v.1.2.0", "v.next", "v.2.0.0-rc.1" })
        {
            await this.Repositories.GitAsync(this.Ci, "push", "-q", "origin", $"{other}:refs/tags/{name}");
        }

        var tree = await this.Repositories.GitAsync(this.Ci, "rev-parse", "HEAD^{tree}");
        await this.Repositories.GitAsync(this.Ci, "push", "-q", "origin", $"{tree}:refs/tags/v.3.0.0", $"{other}:{Pending}v.4.0.0");
        await this.Repositories.TagAsync(this.Dev, "v.9.9.9");
        await this.Repositories.TagAsync(this.Dev, "v.1.0.0");
        await this.Repositories.GitAsync(this.Dev, "update-ref", Pending + "v.0.1.0", "HEAD");
        var (context, output, error) = this.Context();

        var code = await TagCheckCommand.RunAsync(context, new TagCheckOptions(new ServerOptions()), CancellationToken.None);

        code.Should().Be(1, error.ToString());
        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        lines.Should().HaveCount(11);
        lines[0].Should().StartWith("error: 1.0.0 is at more than one commit: ").And.Contain($"v.1.0.0 at {this.Commit[..7]}").And.Contain($"v.1.0.0.0 at {other[..7]}");
        lines[1].Should().StartWith("error: Not at a commit").And.EndWith(": v.3.0.0.");
        lines.Skip(2).Should().OnlyContain(x => x.StartsWith("warning: ", StringComparison.Ordinal));
        lines.Should().ContainSingle(x => x.Contains($"{Pending}v.1.1.0 is left beside the release tag of 1.1.0", StringComparison.Ordinal))
            .And.ContainSingle(x => x.EndsWith("ignores it: v.next.", StringComparison.Ordinal))
            .And.ContainSingle(x => x.Contains("A prerelease", StringComparison.Ordinal) && x.EndsWith(": v.2.0.0-rc.1.", StringComparison.Ordinal))
            .And.ContainSingle(x => x.Contains("Not spelled", StringComparison.Ordinal) && x.EndsWith(": v.1.0.0.0.", StringComparison.Ordinal))
            .And.ContainSingle(x => x.Contains("Lightweight", StringComparison.Ordinal) && x.EndsWith(": v.1.0.0.0, v.1.2.0.", StringComparison.Ordinal))
            .And.ContainSingle(x => x.Contains("Versioneer-Run", StringComparison.Ordinal) && x.EndsWith($": {Pending}v.4.0.0.", StringComparison.Ordinal))
            .And.ContainSingle(x => x.Contains("Only in this clone", StringComparison.Ordinal) && x.EndsWith(": v.9.9.9.", StringComparison.Ordinal))
            .And.ContainSingle(x => x.Contains("isn't the one on origin", StringComparison.Ordinal) && x.EndsWith(": v.1.0.0.", StringComparison.Ordinal))
            .And.ContainSingle(x => x.Contains("Stale pending marker", StringComparison.Ordinal) && x.EndsWith($": {Pending}v.0.1.0.", StringComparison.Ordinal));
        error.ToString().Should().Contain("Checked 7 tags and 2 pending markers matching v.* on origin: 2 errors, 9 warnings.");
    }

    [Test]
    public async Task Check_of_a_clean_repository_finds_nothing()
    {
        await this.ReleaseAsync("1.0.0", 30);
        await this.ReserveAsync("1.1.0", 1);
        var (context, output, error) = this.Context();

        (await TagCheckCommand.RunAsync(context, new TagCheckOptions(new ServerOptions()), CancellationToken.None)).Should().Be(0);

        output.ToString().Should().BeEmpty();
        error.ToString().Should().Contain("Checked 1 tag and 1 pending marker matching v.* on origin: 0 errors, 0 warnings.");
    }

    [Test]
    public async Task Check_compares_a_projects_spp_settings()
    {
        File.WriteAllText(Path.Combine(this.Dev, "versioneer.yml"), "package: nuget/Acme.Tool\npatchStep: 10\n");
        File.WriteAllText(Path.Combine(this.Dev, "A.proj"), "<Project><PropertyGroup><SppPatchStep>1</SppPatchStep><SppReleaseTagFormat>v{Version}</SppReleaseTagFormat><SppReleaseMarkerPrefix>refs/versioneer/pending/</SppReleaseMarkerPrefix></PropertyGroup></Project>");
        var (context, output, error) = this.Context();

        var code = await TagCheckCommand.RunAsync(context, new TagCheckOptions(new ServerOptions(), Project: "A.proj"), CancellationToken.None);

        code.Should().Be(1, error.ToString());
        output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Should().Equal(
            "error: SppPatchStep is 1, but patchStep in versioneer.yml is 10: local builds and the pipeline count patches differently.",
            "error: SppReleaseTagFormat is v{Version}, but the release tags are v.*: it should be v.{Version}.");
        var missing = () => TagCheckCommand.RunAsync(context, new TagCheckOptions(new ServerOptions(), Project: "B.proj"), CancellationToken.None);
        await missing.Should().ThrowAsync<FormatException>().WithMessage("--project '*B.proj' doesn't exist.");
    }

    [Test]
    [Arguments("", "", "", "error: The project has no SPP settings")]
    [Arguments("10", "", "refs/versioneer/pending/", "warning: SppReleaseTagFormat isn't set")]
    [Arguments("10", "v.{Version}", "refs/versioneer/pending/", "")]
    [Arguments("10", " v.{Version} ", "refs/other/", "error: SppReleaseMarkerPrefix is refs/other/")]
    public void Spp_settings_must_match_versioneer_yml(string step, string format, string prefix, string expected)
    {
        var properties = new Dictionary<string, string> { ["SppPatchStep"] = step, ["SppReleaseTagFormat"] = format, ["SppReleaseMarkerPrefix"] = prefix };

        var findings = TagCheckCommand.CheckSpp(properties, ReleaseNaming.Create(null, null, null), 10).Select(x => $"{(x.IsError ? "error" : "warning")}: {x.Message}").ToList();

        if (expected.Length == 0)
        {
            findings.Should().BeEmpty();
        }
        else
        {
            findings.Should().ContainSingle().Which.Should().StartWith(expected);
        }
    }

    private async Task<string> PruneAsync(FakeFeed feed, params string[] packages)
    {
        var (context, output, error) = this.Context(handler: feed);
        (await TagPruneCommand.RunAsync(context, new TagPruneOptions(new ServerOptions(), Feed: Feed, Packages: packages, Apply: true), CancellationToken.None)).Should().Be(0, error.ToString());
        return output.ToString();
    }

    private async Task<string[]> RemoteRefsAsync() =>
        [.. (await this.Repositories.GitAsync(this.Remote, "for-each-ref", "--format=%(refname)", "refs/tags", "refs/versioneer")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim())];

    private async Task<string> CommitOnRemoteAsync(string branch)
    {
        var made = await this.Repositories.CommitAsync(this.Ci, "on " + branch);
        await this.Repositories.GitAsync(this.Ci, "push", "-q", "origin", $"{made}:refs/heads/{branch}");
        return made;
    }

    private GitReleaseStore CiStore(double daysOld) =>
        new(this.Ci, ReleaseNaming.Create(null, null, null), new GitRepositoryHistory(this.Ci), new TaggerIdentity(_ => null, () => Now.AddDays(-daysOld)), this.Repositories.Environment);

    private async Task ReserveAsync(string version, double daysOld)
    {
        var reserved = await this.CiStore(daysOld).ReserveAsync(NuGetVersion.Parse(version), this.Commit, new MarkerTrailers(Run7, 1, null, null, "production", "none"), CancellationToken.None);
        reserved.Should().BeOfType<ReserveResult.Created>();
    }

    private async Task ReleaseAsync(string version, double daysOld)
    {
        await this.ReserveAsync(version, daysOld);
        (await this.CiStore(daysOld).CompleteAsync(NuGetVersion.Parse(version), null, null, CancellationToken.None)).Should().BeOfType<CompleteResult.Completed>();
    }

    /// <summary>Releases a version and puts its marker back, as an interrupted <c>vnr complete</c> without atomic pushes leaves it.</summary>
    private async Task LeaveMarkerAsync(string version)
    {
        await this.ReleaseAsync(version, 0);
        await this.Repositories.GitAsync(this.Ci, "push", "-q", "origin", $"refs/tags/v.{version}:{Pending}v.{version}");
    }

    private (CommandContext Context, StringWriter Output, StringWriter Error) Context(string? directory = null, HttpMessageHandler? handler = null)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CommandContext
        {
            Out = output,
            Error = error,
            Environment = _ => null,
            WorkingDirectory = directory ?? this.Dev,
            Handler = handler,
            UtcNow = () => Now,
            ReleaseStores = settings =>
            {
                var history = new GitRepositoryHistory(settings.Directory);
                return (history, new GitReleaseStore(settings.Directory, settings.Naming, history, new TaggerIdentity(_ => null, () => Now), this.Repositories.Environment));
            },
        };
        return (context, output, error);
    }

    /// <summary>A NuGet v3 feed: the versions document of each package by lower-case ID; other packages are 404.</summary>
    private sealed class FakeFeed : HttpMessageHandler
    {
        private readonly Dictionary<string, string> packages = new(StringComparer.Ordinal);

        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

        public string Index { get; init; } = """{"resources":[{"@id":"https://feed.example/other","@type":"SearchQueryService"},{"@id":"https://feed.example/packages","@type":["PackageBaseAddress/3.0.0"]}]}""";

        public string this[string id]
        {
            set => this.packages[id] = value;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = path == "/v3/index.json" ? this.Index : this.packages.GetValueOrDefault(path.Replace("/packages/", string.Empty, StringComparison.Ordinal).Replace("/index.json", string.Empty, StringComparison.Ordinal));
            return Task.FromResult(this.Status != HttpStatusCode.OK || body == null
                ? new HttpResponseMessage(this.Status == HttpStatusCode.OK ? HttpStatusCode.NotFound : this.Status) { RequestMessage = request }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body), RequestMessage = request });
        }
    }
}
