// --------------------------------------------------------------------------------------------------------------------
// <copyright file="GitReleaseStoreTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using NuGet.Versioning;
using TUnit.Core;
using Versioneer.Client.ReleaseStore;
using Versioneer.Client.Runs;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Versioning;

/// <summary>
/// The git release store against a local bare remote, with two clones <c>a</c> and <c>b</c> acting as two runners:
/// create-only markers and their read-back, completion (atomic and ordered), abandoning only a run's own marker, the
/// scoped fetch, and the catalog read from local and remote refs.
/// </summary>
public sealed class GitReleaseStoreTests
{
    private const string Run = "github.com/owner/repo/7";
    private const string OtherRun = "github.com/owner/repo/8";
    private const string MarkerRef = "refs/versioneer/pending/v.1.3.20";
    private const string TagRef = "refs/tags/v.1.3.20";
    private static readonly DateTime Now = new(2026, 12, 26, 10, 20, 30, DateTimeKind.Utc);
    private static readonly NuGetVersion V1320 = NuGetVersion.Parse("1.3.20");

    private TestRepositories? repositories;
    private string? remote;
    private string? a;
    private string? b;
    private string? commit;

    private TestRepositories Repositories => this.repositories!;

    private string Remote => this.remote!;

    private string A => this.a!;

    private string B => this.b!;

    private string Commit => this.commit!;

    [Before(Test)]
    public async Task CreateRepositoriesAsync()
    {
        this.repositories = TestRepositories.Create("vnr-store-");
        this.remote = await this.Repositories.CreateBareAsync();
        this.a = await this.Repositories.CloneAsync(this.Remote, "a");
        this.commit = await this.Repositories.CommitAsync(this.A, "first");
        await this.Repositories.GitAsync(this.A, "push", "-q", "origin", "HEAD:refs/heads/main");
        this.b = await this.Repositories.CloneAsync(this.Remote, "b");
    }

    [After(Test)]
    public void DeleteRepositories()
    {
        this.repositories?.Dispose();
        this.repositories = null;
    }

    [Test]
    public async Task Reserve_is_create_only_so_a_stale_runner_gets_Taken()
    {
        var created = await this.Store(this.A).ReserveAsync(V1320, this.Commit, Trailers(Run, 1), CancellationToken.None);

        var objectId = created.Should().BeOfType<ReserveResult.Created>().Subject.ObjectId;
        (await this.Repositories.GitAsync(this.Remote, "rev-parse", MarkerRef)).Should().Be(objectId);
        (await this.Repositories.GitAsync(this.A, "rev-parse", MarkerRef)).Should().Be(objectId, "later steps of the same job see the marker without fetching");
        (await this.Repositories.GitAsync(this.Remote, "cat-file", "-t", MarkerRef)).Should().Be("tag");
        (await this.Repositories.GitAsync(this.Remote, "rev-parse", MarkerRef + "^{commit}")).Should().Be(this.Commit);

        // b never fetched the marker, and its object differs (another run): the create-only push is refused.
        var taken = await this.Store(this.B).ReserveAsync(V1320, this.Commit, Trailers(OtherRun, 1), CancellationToken.None);

        taken.Should().Be(new ReserveResult.Taken(objectId));
        (await this.Repositories.GitAsync(this.Remote, "rev-parse", MarkerRef)).Should().Be(objectId);
        (await this.Repositories.RunGitAsync(this.B, "rev-parse", "--verify", "--quiet", MarkerRef)).ExitCode.Should().NotBe(0);
    }

    [Test]
    public async Task Reserving_the_same_object_again_is_AlreadyOurs()
    {
        var store = this.Store(this.A);
        var first = await store.ReserveAsync(V1320, this.Commit, Trailers(Run, 1), CancellationToken.None);

        var second = await store.ReserveAsync(V1320, this.Commit, Trailers(Run, 1), CancellationToken.None);

        var objectId = first.Should().BeOfType<ReserveResult.Created>().Subject.ObjectId;
        second.Should().Be(new ReserveResult.AlreadyOurs(objectId), "the clock and the trailers are the same, so mktag gives the same object");
    }

    [Test]
    public async Task A_host_that_hides_the_namespace_from_reads_gives_Hidden_and_the_marker_is_deleted_again()
    {
        await this.Repositories.GitAsync(this.Remote, "config", "uploadpack.hideRefs", "refs/versioneer");

        var result = await this.Store(this.A).ReserveAsync(V1320, this.Commit, Trailers(Run, 1), CancellationToken.None);

        result.Should().BeOfType<ReserveResult.Hidden>();
        (await this.Repositories.GitAsync(this.Remote, "for-each-ref", "refs/versioneer")).Should().BeEmpty("the best-effort delete removed the pushed marker");
        (await this.Repositories.RunGitAsync(this.A, "rev-parse", "--verify", "--quiet", MarkerRef)).ExitCode.Should().NotBe(0);
    }

    [Test]
    public async Task A_host_that_refuses_the_namespace_gives_Refused_with_its_reason()
    {
        await this.Repositories.GitAsync(this.Remote, "config", "receive.hideRefs", "refs/versioneer");

        var result = await this.Store(this.A).ReserveAsync(V1320, this.Commit, Trailers(Run, 1), CancellationToken.None);

        result.Should().BeOfType<ReserveResult.Refused>().Which.Reason.Should().Contain("hidden");
        (await this.Repositories.GitAsync(this.Remote, "for-each-ref", "refs/versioneer")).Should().BeEmpty();
    }

    [Test]
    public async Task Complete_creates_the_annotated_tag_and_deletes_the_marker_atomically_and_is_idempotent()
    {
        await this.Store(this.A).ReserveAsync(V1320, this.Commit, Trailers(Run, 1), CancellationToken.None);
        var store = this.Store(this.B);

        var result = await store.CompleteAsync(V1320, new RunIdentity(Run, 2), null, CancellationToken.None);

        var completed = result.Should().BeOfType<CompleteResult.Completed>().Subject;
        completed.Should().Match<CompleteResult.Completed>(x => x.Atomic && x.TagCreated && x.Warning == null);
        store.Capabilities.AtomicComplete.Should().BeTrue();
        await this.AssertReleasedAsync(completed.TagObjectId);
        (await this.Repositories.GitAsync(this.B, "rev-parse", TagRef)).Should().Be(completed.TagObjectId);
        (await this.Repositories.RunGitAsync(this.B, "rev-parse", "--verify", "--quiet", MarkerRef)).ExitCode.Should().NotBe(0);

        (await store.CompleteAsync(V1320, new RunIdentity(Run, 2), null, CancellationToken.None)).Should().Be(new CompleteResult.AlreadyCompleted(Run, true));
        (await this.Store(this.A).CompleteAsync(V1320, new RunIdentity(OtherRun, 1), null, CancellationToken.None)).Should().Be(new CompleteResult.AlreadyCompleted(Run, false));
        (await this.Store(this.A).CompleteAsync(V1320, null, null, CancellationToken.None)).Should().Be(new CompleteResult.AlreadyCompleted(Run, null));
        (await this.Repositories.RunGitAsync(this.A, "rev-parse", "--verify", "--quiet", MarkerRef)).ExitCode.Should().NotBe(0, "a later complete also drops the stale local marker");
    }

    [Test]
    public async Task Complete_falls_back_to_ordered_pushes_on_a_host_without_atomic_pushes()
    {
        await this.Store(this.A).ReserveAsync(V1320, this.Commit, Trailers(Run, 1), CancellationToken.None);
        await this.Repositories.GitAsync(this.Remote, "config", "receive.advertiseAtomic", "false");
        var store = this.Store(this.A);

        var result = await store.CompleteAsync(V1320, new RunIdentity(Run, 1), null, CancellationToken.None);

        var completed = result.Should().BeOfType<CompleteResult.Completed>().Subject;
        completed.Should().Match<CompleteResult.Completed>(x => !x.Atomic && x.TagCreated && x.Warning == null);
        store.Capabilities.AtomicComplete.Should().BeFalse();
        await this.AssertReleasedAsync(completed.TagObjectId);
    }

    [Test]
    public async Task Complete_after_an_interruption_that_left_the_tag_and_the_marker_deletes_the_marker()
    {
        await this.Store(this.A).ReserveAsync(V1320, this.Commit, Trailers(Run, 1), CancellationToken.None);
        await this.Repositories.TagAsync(this.B, "v.1.3.20", "1.3.20", this.Commit);
        await this.Repositories.GitAsync(this.B, "push", "-q", "origin", TagRef);
        var tagId = await this.Repositories.GitAsync(this.Remote, "rev-parse", TagRef);

        var result = await this.Store(this.A).CompleteAsync(V1320, new RunIdentity(Run, 1), null, CancellationToken.None);

        result.Should().Be(new CompleteResult.Completed(tagId, false, false, null));
        (await this.Repositories.GitAsync(this.Remote, "for-each-ref", "refs/versioneer")).Should().BeEmpty();
        (await this.Repositories.GitAsync(this.Remote, "rev-parse", TagRef)).Should().Be(tagId, "the existing tag is kept");
    }

    [Test]
    public async Task Complete_reports_a_tag_at_another_commit_and_a_version_that_was_never_reserved()
    {
        await this.Store(this.A).ReserveAsync(V1320, this.Commit, Trailers(Run, 1), CancellationToken.None);
        var other = await this.Repositories.CommitAsync(this.B, "other");
        await this.Repositories.TagAsync(this.B, "v.1.3.20", "1.3.20", other);
        await this.Repositories.GitAsync(this.B, "push", "-q", "origin", "HEAD:refs/heads/other", TagRef);

        (await this.Store(this.A).CompleteAsync(V1320, null, null, CancellationToken.None)).Should().Be(new CompleteResult.TagElsewhere(other));
        (await this.Repositories.GitAsync(this.Remote, "rev-parse", MarkerRef + "^{commit}")).Should().Be(this.Commit, "the marker is kept");
        (await this.Store(this.A).CompleteAsync(NuGetVersion.Parse("1.3.30"), null, null, CancellationToken.None)).Should().BeOfType<CompleteResult.MarkerMissing>();
    }

    [Test]
    public async Task A_reserve_that_loses_the_race_on_the_remote_side_is_Taken_and_a_refusal_of_the_host_is_Refused()
    {
        // Both pushers saw no marker; the other one's update lands first, so receive-pack refuses this one under its
        // ref lock: "[remote rejected] (reference already exists)", not git's own "[rejected] (stale info)".
        this.InstallRacingHook($"git update-ref {MarkerRef} {this.Commit} \"\"");

        var raced = await this.Store(this.A).ReserveAsync(V1320, this.Commit, Trailers(Run, 1), CancellationToken.None);

        raced.Should().Be(new ReserveResult.Taken(this.Commit), "the remote holds another object at the marker now");
        (await this.Repositories.GitAsync(this.Remote, "rev-parse", MarkerRef)).Should().Be(this.Commit, "create-only: the winner's marker stays");

        // A refusal that leaves no marker behind is the host's, whatever its wording.
        await this.Repositories.GitAsync(this.Remote, "update-ref", "-d", MarkerRef);
        this.InstallHook("#!/bin/sh\ncat >/dev/null\necho 'refs/versioneer is protected' >&2\nexit 1\n");
        var refused = await this.Store(this.A).ReserveAsync(V1320, this.Commit, Trailers(Run, 1), CancellationToken.None);

        refused.Should().BeOfType<ReserveResult.Refused>().Which.Reason.Should().Contain("pre-receive hook declined");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_complete_that_loses_the_race_on_the_remote_side_reads_the_remote_again(bool atomic)
    {
        await this.Store(this.A).ReserveAsync(V1320, this.Commit, Trailers(Run, 1), CancellationToken.None);
        if (!atomic)
        {
            await this.Repositories.GitAsync(this.Remote, "config", "receive.advertiseAtomic", "false");
        }

        // Another vnr complete releases the version after this one read the remote: the tag appears, the marker goes.
        this.InstallRacingHook($"git update-ref {TagRef} {this.Commit} \"\" && git update-ref -d {MarkerRef}");

        var result = await this.Store(this.B).CompleteAsync(V1320, new RunIdentity(Run, 1), null, CancellationToken.None);

        result.Should().Be(new CompleteResult.AlreadyCompleted(null, false), "the push failed with a [remote rejected] status, and the remote then showed the release");
        (await this.Repositories.GitAsync(this.Remote, "for-each-ref", "--format=%(refname)", "refs/versioneer/", "refs/tags/")).Should().Be(TagRef);
    }

    [Test]
    public async Task Complete_takes_only_this_build_s_marker()
    {
        var reserved = await this.Store(this.A).ReserveAsync(V1320, this.Commit, Trailers(Run, 1), CancellationToken.None);
        var objectId = reserved.Should().BeOfType<ReserveResult.Created>().Subject.ObjectId;
        var store = this.Store(this.B);

        var otherRun = await store.CompleteAsync(V1320, new RunIdentity(OtherRun, 1), null, CancellationToken.None);
        var otherMarker = await store.CompleteAsync(V1320, new RunIdentity(Run, 1), new string('0', 40), CancellationToken.None);

        otherRun.Should().BeOfType<CompleteResult.NotOurs>().Which.Reason.Should().Be($"it was reserved by run {Run}, not by this run ({OtherRun})");
        otherMarker.Should().BeOfType<CompleteResult.NotOurs>().Which.Reason.Should().Be($"its object is {objectId}, not the --marker {new string('0', 40)}");
        (await this.Repositories.GitAsync(this.Remote, "for-each-ref", "--format=%(refname)", "refs/versioneer/", "refs/tags/")).Should().Be(MarkerRef, "nothing changed");
        var completed = await store.CompleteAsync(V1320, new RunIdentity(OtherRun, 1), objectId.ToUpperInvariant(), CancellationToken.None);
        completed.Should().BeOfType<CompleteResult.Completed>("--marker names the marker, whatever the run");
    }

    [Test]
    public async Task Abandon_deletes_only_the_run_attempts_own_marker()
    {
        var store = this.Store(this.A);
        var objectId = ((ReserveResult.Created)await store.ReserveAsync(V1320, this.Commit, Trailers(Run, 1), CancellationToken.None)).ObjectId;
        var other = this.Store(this.B);

        (await other.AbandonAsync(V1320, new RunIdentity(Run, 2), null, CancellationToken.None)).Should().BeOfType<AbandonResult.NotOurs>().Which.Reason.Should().Contain("attempt 1, not 2");
        (await other.AbandonAsync(V1320, new RunIdentity(OtherRun, 1), null, CancellationToken.None)).Should().BeOfType<AbandonResult.NotOurs>().Which.Reason.Should().Contain(Run);
        (await other.AbandonAsync(V1320, new RunIdentity(Run, null), null, CancellationToken.None)).Should().BeOfType<AbandonResult.NotOurs>("without an attempt and without --marker nothing matches on the run alone");
        (await other.AbandonAsync(V1320, null, null, CancellationToken.None)).Should().BeOfType<AbandonResult.NotOurs>().Which.Reason.Should().Contain("no run identity");
        (await other.AbandonAsync(V1320, new RunIdentity(Run, 1), new string('0', 40), CancellationToken.None)).Should().BeOfType<AbandonResult.NotOurs>().Which.Reason.Should().Contain("--marker");
        (await this.Repositories.GitAsync(this.Remote, "rev-parse", MarkerRef)).Should().Be(objectId, "every refusal kept the marker");

        (await other.AbandonAsync(V1320, new RunIdentity(Run, 1), null, CancellationToken.None)).Should().BeOfType<AbandonResult.Deleted>();
        (await this.Repositories.GitAsync(this.Remote, "for-each-ref", "refs/versioneer")).Should().BeEmpty();
        (await store.AbandonAsync(V1320, new RunIdentity(Run, 1), null, CancellationToken.None)).Should().BeOfType<AbandonResult.Missing>();
        (await this.Repositories.RunGitAsync(this.A, "rev-parse", "--verify", "--quiet", MarkerRef)).ExitCode.Should().NotBe(0, "the stale local marker is dropped too");
    }

    [Test]
    public async Task Abandon_matches_a_marker_without_an_attempt_by_its_object()
    {
        var store = this.Store(this.A);
        var objectId = ((ReserveResult.Created)await store.ReserveAsync(V1320, this.Commit, Trailers(Run, null), CancellationToken.None)).ObjectId;
        (await this.Repositories.GitAsync(this.Remote, "for-each-ref", "--format=%(contents)", MarkerRef)).Should().NotContain(MarkerTrailers.RunAttemptKey);

        (await store.AbandonAsync(V1320, new RunIdentity(Run, null), null, CancellationToken.None)).Should().BeOfType<AbandonResult.NotOurs>();
        (await store.AbandonAsync(V1320, new RunIdentity(Run, null), objectId.ToUpperInvariant(), CancellationToken.None)).Should().BeOfType<AbandonResult.Deleted>();
    }

    [Test]
    public async Task A_rerun_finds_its_marker_by_the_run_after_the_fetch()
    {
        await this.Store(this.A).ReserveAsync(V1320, this.Commit, Trailers(Run, 1), CancellationToken.None);
        var store = this.Store(this.B);

        await store.SyncAsync(CancellationToken.None);
        var catalog = await ReleaseCatalogs.LoadAsync(store, this.Commit, ReleaseSource.Local, CancellationToken.None);

        var reused = catalog.FindRun(new RunIdentity(Run, 2));
        reused.Should().NotBeNull();
        reused!.Version.Should().Be(V1320);
        reused.Should().Match<ReleaseRef>(x => x.Kind == ReleaseRefKind.Pending && x.InHeadHistory && x.Commit == this.Commit && x.Trailers!.RunAttempt == 1);
        catalog.FindRun(new RunIdentity(OtherRun, 1)).Should().BeNull();
    }

    [Test]
    public async Task Sync_prunes_release_tags_and_markers_and_leaves_other_refs_alone()
    {
        await this.Repositories.TagAsync(this.A, "v.1.0.0", "1.0.0");
        await this.Repositories.TagAsync(this.A, "v.1.1.0");
        await this.Repositories.GitAsync(this.A, "push", "-q", "origin", "refs/tags/v.1.0.0", "refs/tags/v.1.1.0");
        await this.Store(this.A).ReserveAsync(NuGetVersion.Parse("1.2.0"), this.Commit, Trailers(Run, 1), CancellationToken.None);
        await this.Repositories.TagAsync(this.B, "other-1");
        await this.Repositories.TagAsync(this.B, "v.9.9.9");
        await this.Repositories.GitAsync(this.B, "branch", "feature");
        var store = this.Store(this.B);

        await store.SyncAsync(CancellationToken.None);
        (await this.RefsAsync(this.B)).Should().Contain(["refs/tags/v.1.0.0", "refs/tags/v.1.1.0", "refs/versioneer/pending/v.1.2.0", "refs/tags/other-1", "refs/heads/feature"]);

        await this.Repositories.GitAsync(this.Remote, "tag", "-d", "v.1.1.0");
        await this.Repositories.GitAsync(this.Remote, "update-ref", "-d", "refs/versioneer/pending/v.1.2.0");
        await store.SyncAsync(CancellationToken.None);

        var refs = await this.RefsAsync(this.B);
        refs.Should().Contain(["refs/tags/v.1.0.0", "refs/tags/other-1", "refs/heads/feature", "refs/heads/main"], "the fetch is scoped to the release tags and markers, and --prune-tags isn't used");
        refs.Should().NotContain(["refs/tags/v.1.1.0", "refs/versioneer/pending/v.1.2.0", "refs/tags/v.9.9.9"], "within its refspecs the remote is the truth");
    }

    [Test]
    public async Task Sync_fails_with_the_remotes_error()
    {
        var store = new GitReleaseStore(this.A, ReleaseNaming.Create(null, null, "nowhere"), new GitRepositoryHistory(this.A), this.Tagger(), this.Repositories.Environment);

        var act = () => store.SyncAsync(CancellationToken.None);

        (await act.Should().ThrowAsync<ReleaseStoreException>()).Which.Message.Should().StartWith("git fetch nowhere failed: ");
    }

    [Test]
    public async Task The_catalog_reads_markers_tags_and_lightweight_tags_and_finds_the_base()
    {
        var first = this.Commit;
        await this.Repositories.TagAsync(this.A, "v.1.3.10");
        var second = await this.Repositories.CommitAsync(this.A, "second");
        await this.Repositories.GitAsync(this.A, "push", "-q", "origin", "HEAD:refs/heads/main", "refs/tags/v.1.3.10");
        var store = this.Store(this.A);
        await store.ReserveAsync(V1320, second, Trailers(Run, 1), CancellationToken.None);

        // A pending marker on the history is the base.
        var catalog = await ReleaseCatalogs.LoadAsync(store, second, ReleaseSource.Local, CancellationToken.None);
        catalog.Base.Should().Match<ReleaseRef>(x => x.Version == V1320 && x.Kind == ReleaseRefKind.Pending && x.Trailers!.Run == Run);
        catalog.Entries.Single(x => x.Version == NuGetVersion.Parse("1.3.10")).Should().Match<ReleaseRef>(
            x => x.Kind == ReleaseRefKind.Release && x.Trailers == null && x.Commit == first && x.ObjectId == first && x.InHeadHistory);
        catalog.AtCommit(second).Select(x => x.Version).Should().Equal(V1320);

        // A maintenance branch from the first commit: the unmerged marker above the base is out of order.
        await this.Repositories.GitAsync(this.A, "checkout", "-q", "-b", "maintenance", first);
        var maintenance = await this.Repositories.CommitAsync(this.A, "fix");
        var onBranch = await ReleaseCatalogs.LoadAsync(store, maintenance, ReleaseSource.Local, CancellationToken.None);
        onBranch.Base!.Version.Should().Be(NuGetVersion.Parse("1.3.10"));
        onBranch.Taken.Should().Contain(new TakenVersion(V1320, false));
        var act = () => ReleaseNumbering.Next(Input(onBranch));
        act.Should().Throw<VersioningException>().Which.Error.Should().Be(VersioningError.OutOfOrder);

        // A release tag beside the marker of the same version counts as released.
        await this.Repositories.TagAsync(this.A, "v.1.3.20", "1.3.20", second);
        var released = await ReleaseCatalogs.LoadAsync(store, second, ReleaseSource.Local, CancellationToken.None);
        released.Base.Should().Match<ReleaseRef>(x => x.Version == V1320 && x.Kind == ReleaseRefKind.Release && x.RefName == TagRef);
        released.Entries.Should().HaveCount(2);
    }

    [Test]
    public async Task A_unit_pattern_keeps_its_own_tags_and_markers()
    {
        var unit = this.Store(this.A, "Unit/v.*");
        await this.Repositories.TagAsync(this.A, "v.5.0.0");
        await this.Repositories.TagAsync(this.A, "Unit/v.1.0.0", "1.0.0");

        var result = await unit.ReserveAsync(NuGetVersion.Parse("2.0.0"), this.Commit, Trailers(Run, 1), CancellationToken.None);

        result.Should().BeOfType<ReserveResult.Created>();
        (await this.RefsAsync(this.Remote)).Should().Contain("refs/versioneer/pending/Unit/v.2.0.0");
        (await unit.ListLocalAsync(this.Commit, CancellationToken.None)).Select(x => x.RefName).Should().BeEquivalentTo(["refs/tags/Unit/v.1.0.0", "refs/versioneer/pending/Unit/v.2.0.0"]);
        (await this.Store(this.A).ListLocalAsync(this.Commit, CancellationToken.None)).Select(x => x.RefName).Should().Equal("refs/tags/v.5.0.0");
        (await unit.CheckRemoteAsync(NuGetVersion.Parse("2.0.0"), CancellationToken.None)).MarkerRef.Should().Be("refs/versioneer/pending/Unit/v.2.0.0");
    }

    [Test]
    public async Task Local_reads_work_without_a_remote()
    {
        var offline = await this.Repositories.InitAsync("offline");
        var head = await this.Repositories.CommitAsync(offline, "first");
        await this.Repositories.TagAsync(offline, "v.1.0.0", "1.0.0");
        var store = new GitReleaseStore(offline, ReleaseNaming.Create(null, null, null), new GitRepositoryHistory(offline), this.Tagger(), this.Repositories.Environment);

        var catalog = await ReleaseCatalogs.LoadAsync(store, head, ReleaseSource.Local, CancellationToken.None);

        catalog.Base.Should().Match<ReleaseRef>(x => x.Version == NuGetVersion.Parse("1.0.0") && x.Commit == head);
        var act = () => ReleaseCatalogs.LoadAsync(store, head, ReleaseSource.Remote, CancellationToken.None);
        (await act.Should().ThrowAsync<ReleaseStoreException>()).Which.Message.Should().StartWith("git ls-remote origin failed: ");
    }

    [Test]
    public async Task The_remote_listing_sees_a_marker_only_the_remote_has()
    {
        await this.Store(this.B).ReserveAsync(NuGetVersion.Parse("1.4.0"), this.Commit, Trailers(OtherRun, 1), CancellationToken.None);
        var store = this.Store(this.A);

        var local = await ReleaseCatalogs.LoadAsync(store, this.Commit, ReleaseSource.Local, CancellationToken.None);
        var online = await ReleaseCatalogs.LoadAsync(store, this.Commit, ReleaseSource.Remote, CancellationToken.None);

        local.Entries.Should().BeEmpty();
        online.Taken.Should().Equal(new TakenVersion(NuGetVersion.Parse("1.4.0"), true));
        online.Base!.Should().Match<ReleaseRef>(x => x.Kind == ReleaseRefKind.Pending && x.Trailers == null);
    }

    [Test]
    public async Task Ls_remote_gives_the_peeled_commit_of_a_marker()
    {
        var objectId = ((ReserveResult.Created)await this.Store(this.A).ReserveAsync(V1320, this.Commit, Trailers(Run, 1), CancellationToken.None)).ObjectId;

        var (exitCode, output, error) = await this.Repositories.RunGitAsync(this.B, "ls-remote", "origin", "refs/versioneer/pending/*");
        var remoteEntries = await this.Store(this.B).ListRemoteAsync(this.Commit, CancellationToken.None);
        var state = await this.Store(this.B).CheckRemoteAsync(V1320, CancellationToken.None);

        exitCode.Should().Be(0, error);
        output.Should().Contain($"{this.Commit}\t{MarkerRef}^{{}}", "hosts peel annotated tags outside refs/tags too");
        remoteEntries.Should().ContainSingle().Which.Should().Be(new ReleaseRef(V1320, ReleaseRefKind.Pending, MarkerRef, objectId, this.Commit, null, true));
        state.Should().Be(new RemoteVersionState(null, null, null, MarkerRef, objectId, this.Commit));
    }

    [Test]
    public async Task Check_remote_finds_an_equivalent_four_part_name()
    {
        await this.Repositories.GitAsync(this.A, "push", "-q", "origin", $"{this.Commit}:refs/tags/v.1.3.1.0");

        var state = await this.Store(this.B).CheckRemoteAsync(NuGetVersion.Parse("1.3.1"), CancellationToken.None);

        state.Should().Be(new RemoteVersionState("refs/tags/v.1.3.1.0", this.Commit, this.Commit, null, null, null));
    }

    [Test]
    [Arguments("git version 2.56.0.windows.4", 2, 56)]
    [Arguments("git version 2.31.0\n", 2, 31)]
    [Arguments("git version 3.0.1 (Apple Git-200)", 3, 0)]
    public async Task The_git_version_is_parsed(string output, int major, int minor)
    {
        GitReleaseStore.ParseGitVersion(output).Should().Be(new Version(major, minor));
        GitReleaseStore.ParseGitVersion("git version 2.30.9")!.Should().BeLessThan(GitReleaseStore.MinimumGitVersion);
        GitReleaseStore.ParseGitVersion("no version").Should().BeNull();
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("remote: Write access to repository not granted.\nfatal: unable to access 'https://github.com/acme/Shop/': The requested URL returned error: 403", true)]
    [Arguments("remote: Permission to acme/Shop.git denied to github-actions[bot].", true)]
    [Arguments("fatal: unable to access 'https://github.com/acme/Shop/': Could not resolve host: github.com", false)]
    public async Task A_push_refused_for_lack_of_write_access_names_the_permission(string error, bool names)
    {
        var failure = GitReleaseStore.Failure(null, null, error);
        failure.Should().StartWith(error);
        failure.Contains("contents: write", StringComparison.Ordinal).Should().Be(names);
        await Task.CompletedTask;
    }

    [Test]
    public async Task The_tagger_comes_from_the_environment_else_git_config_else_vnr()
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal) { ["GIT_COMMITTER_NAME"] = "Ci <Bot>", ["GIT_COMMITTER_EMAIL"] = "ci@example.com" };
        var config = new Dictionary<string, string>(StringComparer.Ordinal) { ["user.name"] = "Config Name", ["user.email"] = "config@example.com" };
        Task<string?> ReadConfig(string key, CancellationToken cancellationToken) => Task.FromResult(config.GetValueOrDefault(key));
        Task<string?> NoConfig(string key, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        (await new TaggerIdentity(variables.GetValueOrDefault, () => Now).FormatAsync(ReadConfig, CancellationToken.None)).Should().Be("Ci Bot <ci@example.com> 1798280430 +0000");
        (await new TaggerIdentity(_ => null, () => Now).FormatAsync(ReadConfig, CancellationToken.None)).Should().Be("Config Name <config@example.com> 1798280430 +0000");
        (await new TaggerIdentity(_ => null, () => Now).FormatAsync(NoConfig, CancellationToken.None)).Should().Be("vnr <vnr@users.noreply.invalid> 1798280430 +0000");
        TaggerIdentity.Format("x", "y", new DateTime(2026, 12, 26, 11, 20, 30, DateTimeKind.Unspecified)).Should().Be("x <y> 1798284030 +0000", "an unspecified time counts as UTC");
    }

    private static MarkerTrailers Trailers(string run, int? attempt) => new(run, attempt, "1.3.10", new string('a', 40), "production", "none");

    private static ReleaseNumberingInput Input(ReleaseCatalog catalog)
    {
        EcosystemRegistry.Default.TryGet("nuget", out var ecosystem).Should().BeTrue();
        return new ReleaseNumberingInput(
            "nuget/Acme.Tool",
            VersioningScheme.ThreePart,
            1,
            catalog.Taken,
            catalog.Base?.Version,
            false,
            Bump.None,
            null,
            true,
            "production",
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            Now,
            ecosystem!);
    }

    /// <summary>
    /// Installs a <c>pre-receive</c> hook on the remote that runs <paramref name="command"/> once, after the push read
    /// the remote's refs: another runner's update that wins the race on the remote side.
    /// </summary>
    private void InstallRacingHook(string command) =>
        this.InstallHook($"#!/bin/sh\ncat >/dev/null\nif [ ! -f raced ]; then\n  touch raced\n  unset GIT_QUARANTINE_PATH\n  {command}\nfi\nexit 0\n");

    private void InstallHook(string script)
    {
        var path = Path.Combine(this.Remote, "hooks", "pre-receive");
        File.WriteAllText(path, script);
        if (!OperatingSystem.IsWindows())
        {
            // Elsewhere git ignores a hook that isn't executable, and the test would pass or fail without it.
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private TaggerIdentity Tagger() => new(x => this.Repositories.Environment.GetValueOrDefault(x), () => Now);

    private GitReleaseStore Store(string directory, string tagPattern = ReleaseNaming.DefaultTagPattern) =>
        new(directory, ReleaseNaming.Create(tagPattern, null, null), new GitRepositoryHistory(directory), this.Tagger(), this.Repositories.Environment);

    private async Task<IReadOnlyList<string>> RefsAsync(string directory) =>
        (await this.Repositories.GitAsync(directory, "for-each-ref", "--format=%(refname)")).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private async Task AssertReleasedAsync(string tagObjectId)
    {
        (await this.Repositories.GitAsync(this.Remote, "rev-parse", TagRef)).Should().Be(tagObjectId);
        (await this.Repositories.GitAsync(this.Remote, "cat-file", "-t", TagRef)).Should().Be("tag");
        (await this.Repositories.GitAsync(this.Remote, "rev-parse", TagRef + "^{commit}")).Should().Be(this.Commit);
        var message = await this.Repositories.GitAsync(this.Remote, "for-each-ref", "--format=%(contents)", TagRef);
        message.Should().StartWith("1.3.20\n\n");
        MarkerTrailers.Parse(message).Should().Be(Trailers(Run, 1), "the tag carries the marker's trailers");
        (await this.Repositories.GitAsync(this.Remote, "for-each-ref", "refs/versioneer")).Should().BeEmpty();
    }
}
