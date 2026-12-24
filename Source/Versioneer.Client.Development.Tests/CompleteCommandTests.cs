// --------------------------------------------------------------------------------------------------------------------
// <copyright file="CompleteCommandTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using NuGet.Versioning;
using TUnit.Core;
using Versioneer.Client.Commands;
using Versioneer.Client.ReleaseStore;

/// <summary>
/// <c>vnr complete</c> (ADR 0024) through the command, against a local bare remote: the marker becomes the release tag
/// (atomic, or ordered when the remote doesn't advertise atomic pushes), repeating it is harmless, a tag of another run
/// only warns, a skipped publish deletes only this run attempt's own marker, and other outcomes keep it.
/// </summary>
public sealed class CompleteCommandTests
{
    private const string Repository = "acme/Acme.Tool";
    private const string Run7 = "github.com/acme/Acme.Tool/7";
    private const string MarkerRef = "refs/versioneer/pending/v.1.3.20";
    private const string TagRef = "refs/tags/v.1.3.20";
    private const string Formats = "version={Version} outcome={Outcome} result={Result} tag={Tag}{NL}";
    private static readonly DateTime Now = new(2026, 12, 26, 10, 20, 30, DateTimeKind.Utc);
    private static readonly NuGetVersion V1320 = NuGetVersion.Parse("1.3.20");

    private TestRepositories? repositories;
    private string? remote;
    private string? work;
    private string? commit;

    private TestRepositories Repositories => this.repositories!;

    private string Remote => this.remote!;

    private string Work => this.work!;

    private string Commit => this.commit!;

    [Before(Test)]
    public async Task CreateRepositoriesAsync()
    {
        this.repositories = TestRepositories.Create("vnr-complete-");
        this.remote = await this.Repositories.CreateBareAsync();
        this.work = await this.Repositories.CloneAsync(this.Remote, "work");
        this.commit = await this.Repositories.CommitAsync(this.Work, "first");
        await this.Repositories.GitAsync(this.Work, "push", "-q", "origin", "HEAD:refs/heads/main");
        File.WriteAllText(Path.Combine(this.Work, "versioneer.yml"), "package: nuget/Acme.Tool\n");
    }

    [After(Test)]
    public void DeleteRepositories()
    {
        this.repositories?.Dispose();
        this.repositories = null;
    }

    [Test]
    public async Task Success_turns_the_marker_into_the_release_tag_in_one_atomic_push_and_repeating_it_changes_nothing()
    {
        await this.ReserveAsync(V1320, Run7, 1);
        var (context, output, error) = this.Context("7", "1");
        var (again, againOutput, againError) = this.Context("7", "2");

        var code = await CompleteCommand.RunAsync(context, Options("1.3.20+sha.0123abc", "success"), CancellationToken.None);
        var repeated = await CompleteCommand.RunAsync(again, Options("1.3.20", "success"), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        repeated.Should().Be(0, againError.ToString());
        output.ToString().Should().Be($"version=1.3.20 outcome=success result=completed tag=v.1.3.20{Environment.NewLine}", "the metadata isn't part of the tag's name");
        againOutput.ToString().Should().Be($"version=1.3.20 outcome=success result=already-completed tag=v.1.3.20{Environment.NewLine}");
        error.ToString().Should().Contain($"Released 1.3.20: created v.1.3.20 (").And.Contain($") on origin and deleted {MarkerRef} in one atomic push.");
        againError.ToString().Should().Contain("v.1.3.20 exists on origin already and no marker is left: 1.3.20 is released (by run github.com/acme/Acme.Tool/7).").And.NotContain("warning");
        await this.AssertReleasedAsync();
    }

    [Test]
    public async Task Without_atomic_pushes_the_tag_comes_first_and_then_the_marker_is_deleted()
    {
        await this.ReserveAsync(V1320, Run7, 1);
        await this.Repositories.GitAsync(this.Remote, "config", "receive.advertiseAtomic", "false");
        var (context, output, error) = this.Context("7", "1");

        var code = await CompleteCommand.RunAsync(context, Options("1.3.20", "Succeeded"), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        output.ToString().Should().Contain("result=completed");
        error.ToString().Should().Contain($"and deleted {MarkerRef}, the tag first, as the remote doesn't support atomic pushes.");
        await this.AssertReleasedAsync();
    }

    [Test]
    public async Task A_release_tag_of_another_run_completes_with_a_warning()
    {
        await this.ReserveAsync(V1320, Run7, 1);
        var (context, _, error) = this.Context("7", "1");
        (await CompleteCommand.RunAsync(context, Options("1.3.20", "success"), CancellationToken.None)).Should().Be(0, error.ToString());
        var (other, output, otherError) = this.Context("8", "1");

        var code = await CompleteCommand.RunAsync(other, Options("1.3.20", "success"), CancellationToken.None);

        code.Should().Be(0, "a tag of another run is a warning, not a failure");
        output.ToString().Should().Contain("result=already-completed");
        otherError.ToString().Should().Contain($"vnr: warning: v.1.3.20 exists on origin already, released by run {Run7}, not by this run (github.com/acme/Acme.Tool/8). Check that 1.3.20 is the version this run published.");
    }

    [Test]
    public async Task Success_refuses_a_marker_of_another_run_or_another_object_and_keeps_it()
    {
        var objectId = await this.ReserveAsync(V1320, Run7, 1);
        var (otherRun, otherOutput, _) = this.Context("8", "1");
        var (wrongMarker, _, _) = this.Context("7", "1");
        var (own, ownOutput, ownError) = this.Context("7", "1");

        var byOtherRun = () => CompleteCommand.RunAsync(otherRun, Options("1.3.20", "success"), CancellationToken.None);
        var byWrongMarker = () => CompleteCommand.RunAsync(wrongMarker, Options("1.3.20", "success") with { Marker = new string('0', 40) }, CancellationToken.None);

        await byOtherRun.Should().ThrowAsync<FormatException>().WithMessage($"{MarkerRef} on origin isn't this build's reservation of 1.3.20 (it was reserved by run {Run7}, not by this run (github.com/acme/Acme.Tool/8)), so it is kept and no tag is created: *");
        await byWrongMarker.Should().ThrowAsync<FormatException>().WithMessage($"{MarkerRef} on origin isn't this build's reservation of 1.3.20 (its object is {objectId}, not the --marker {new string('0', 40)})*");
        otherOutput.ToString().Should().BeEmpty();
        (await this.Repositories.GitAsync(this.Remote, "for-each-ref", "--format=%(refname)", "refs/versioneer/", "refs/tags/")).Should().Be(MarkerRef, "the marker is kept and no tag is created");

        var code = await CompleteCommand.RunAsync(own, Options("1.3.20", "success") with { Marker = objectId }, CancellationToken.None);

        code.Should().Be(0, ownError.ToString());
        ownOutput.ToString().Should().Contain("result=completed");
        await this.AssertReleasedAsync();
    }

    [Test]
    public async Task Skipped_deletes_only_this_run_attempts_own_marker()
    {
        await this.ReserveAsync(V1320, Run7, 1);
        var (secondAttempt, secondOutput, secondError) = this.Context("7", "2");
        var (otherRun, otherOutput, otherError) = this.Context("8", "1");
        var (own, ownOutput, ownError) = this.Context("7", "1");
        var (repeat, repeatOutput, repeatError) = this.Context("7", "1");

        var kept = await CompleteCommand.RunAsync(secondAttempt, Options("1.3.20", "skipped"), CancellationToken.None);
        var keptForOther = await CompleteCommand.RunAsync(otherRun, Options("1.3.20", "skipped"), CancellationToken.None);
        var markerAfterKept = await this.Repositories.RunGitAsync(this.Remote, "rev-parse", "--verify", "--quiet", MarkerRef);
        var deleted = await CompleteCommand.RunAsync(own, Options("1.3.20", "skipped"), CancellationToken.None);
        var nothing = await CompleteCommand.RunAsync(repeat, Options("1.3.20", "skipped"), CancellationToken.None);

        new[] { kept, keptForOther, deleted, nothing }.Should().AllBeEquivalentTo(0);
        secondOutput.ToString().Should().Contain("outcome=skipped result=kept");
        secondError.ToString().Should().Contain($"The publish was skipped, but {MarkerRef} is kept: it was reserved by attempt 1, not 2.");
        otherOutput.ToString().Should().Contain("result=kept");
        otherError.ToString().Should().Contain($"it was reserved by run {Run7}, not github.com/acme/Acme.Tool/8.");
        markerAfterKept.ExitCode.Should().Be(0, "attempt 2 and run 8 kept attempt 1's marker");
        ownOutput.ToString().Should().Contain("result=abandoned");
        ownError.ToString().Should().Contain($"The publish was skipped: deleted {MarkerRef}, this run's reservation of 1.3.20, on origin.");
        repeatOutput.ToString().Should().Contain("result=nothing");
        repeatError.ToString().Should().Contain($"The publish was skipped, and origin has no marker {MarkerRef}: nothing to delete.");
        (await this.Repositories.GitAsync(this.Remote, "for-each-ref", "refs/versioneer/", "refs/tags/")).Should().BeEmpty();
    }

    [Test]
    public async Task Skipped_with_the_marker_ID_deletes_the_marker_of_a_run_without_attempts()
    {
        var markerId = await this.ReserveAsync(V1320, Run7, null);
        var (noAttempt, _, noAttemptError) = this.Context("7", null);
        var (withMarker, output, error) = this.Context("7", null);

        var kept = await CompleteCommand.RunAsync(noAttempt, Options("1.3.20", "skipped"), CancellationToken.None);
        var deleted = await CompleteCommand.RunAsync(withMarker, Options("1.3.20", "skipped") with { Marker = markerId }, CancellationToken.None);

        kept.Should().Be(0);
        noAttemptError.ToString().Should().Contain("it or the run names no attempt, and without --marker vnr doesn't match on the run alone");
        deleted.Should().Be(0, error.ToString());
        output.ToString().Should().Contain("result=abandoned");
        (await this.Repositories.GitAsync(this.Remote, "for-each-ref", "refs/versioneer/")).Should().BeEmpty();
    }

    [Test]
    public async Task Without_a_run_identity_skipped_keeps_the_marker_and_other_outcomes_always_keep_it()
    {
        await this.ReserveAsync(V1320, Run7, 1);
        var (local, localOutput, localError) = this.Context(null, null);
        var (failed, failedOutput, failedError) = this.Context("7", "1");
        var (cancelled, _, cancelledError) = this.Context("7", "1");
        var (blank, blankOutput, blankError) = this.Context("7", "1");
        var (unknown, _, unknownError) = this.Context("7", "1");

        var codes = new[]
        {
            await CompleteCommand.RunAsync(local, Options("1.3.20", "skipped"), CancellationToken.None),
            await CompleteCommand.RunAsync(failed, Options("1.3.20", "failure"), CancellationToken.None),
            await CompleteCommand.RunAsync(cancelled, Options("1.3.20", "Canceled"), CancellationToken.None),
            await CompleteCommand.RunAsync(blank, Options("1.3.20", " "), CancellationToken.None),
            await CompleteCommand.RunAsync(unknown, Options("1.3.20", "neutral"), CancellationToken.None),
        };

        codes.Should().AllBeEquivalentTo(0);
        localOutput.ToString().Should().Contain("outcome=skipped result=kept");
        localError.ToString().Should().Contain($"vnr: warning: kept {MarkerRef}: the publish was skipped, but vnr has no run identity (--run, or the CI system's) and no --marker");
        failedOutput.ToString().Should().Contain("outcome=failure result=kept");
        failedError.ToString().Should().Contain($"Kept {MarkerRef}: the publish failed, so 1.3.20 stays reserved; a re-run of this run reuses 1.3.20, and vnr complete --publish-outcome success turns it into v.1.3.20.");
        cancelledError.ToString().Should().Contain("the publish was cancelled");
        blankOutput.ToString().Should().Contain("outcome=unknown result=kept");
        blankError.ToString().Should().Contain("the publish outcome is unknown").And.NotContain("warning");
        unknownError.ToString().Should().Contain("vnr: warning: the publish outcome 'neutral' is unknown");
        (await this.Repositories.GitAsync(this.Remote, "for-each-ref", "--format=%(refname)", "refs/versioneer/", "refs/tags/")).Should().Be(MarkerRef);
    }

    [Test]
    public async Task A_blank_or_prerelease_version_does_nothing_and_an_invalid_one_fails()
    {
        var (context, output, error) = this.Context("7", "1");

        var blank = await CompleteCommand.RunAsync(context, Options(" ", "success"), CancellationToken.None);
        var quoted = await CompleteCommand.RunAsync(context, Options("\"\"", "success"), CancellationToken.None);
        var prerelease = await CompleteCommand.RunAsync(context, Options("1.3.21-u20261226-102030-dev", "success"), CancellationToken.None);
        var invalid = () => CompleteCommand.RunAsync(context, Options("one.two", "success"), CancellationToken.None);

        new[] { blank, quoted, prerelease }.Should().AllBeEquivalentTo(0);
        output.ToString().Should().Be(
            $"version= outcome=success result=nothing tag={Environment.NewLine}" +
            $"version= outcome=success result=nothing tag={Environment.NewLine}" +
            $"version=1.3.21-u20261226-102030-dev outcome=success result=nothing tag={Environment.NewLine}");
        error.ToString().Should().Contain("No version: nothing to complete").And.Contain("1.3.21-u20261226-102030-dev is a prerelease: prereleases have no pending marker, so there is nothing to complete.");
        await invalid.Should().ThrowAsync<FormatException>().WithMessage("--version 'one.two' isn't a version*");
    }

    [Test]
    public async Task Success_fails_without_a_marker_or_tag_and_when_the_tag_is_at_another_commit()
    {
        var (context, _, _) = this.Context("7", "1");
        var missing = () => CompleteCommand.RunAsync(context, Options("1.3.20", "success"), CancellationToken.None);
        await missing.Should().ThrowAsync<FormatException>().WithMessage($"No marker {MarkerRef} and no tag v.1.3.20 on origin: vnr conclude didn't reserve 1.3.20, or the marker was deleted.");

        var other = await this.Repositories.CommitAsync(this.Work, "second");
        await this.Repositories.GitAsync(this.Work, "push", "-q", "origin", $"{other}:{TagRef}");
        await this.ReserveAsync(V1320, Run7, 1);
        var elsewhere = () => CompleteCommand.RunAsync(context, Options("1.3.20", "success"), CancellationToken.None);

        await elsewhere.Should().ThrowAsync<FormatException>().WithMessage($"v.1.3.20 on origin points to {other[..7]}, not to the commit of {MarkerRef}: 1.3.20 was released from another commit. Delete the marker if it is stale: git push origin :{MarkerRef}");
    }

    [Test]
    public async Task The_tag_pattern_of_versioneer_yml_names_the_tag_and_the_marker_of_a_unit()
    {
        File.WriteAllText(Path.Combine(this.Work, "versioneer.yml"), "package: nuget/Acme.Tool\ntagPattern: Unit/v.*\n");
        await this.ReserveAsync(V1320, Run7, 1, "Unit/v.*");
        var (context, output, error) = this.Context("7", "1");

        var code = await CompleteCommand.RunAsync(context, Options("1.3.20", "success"), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        output.ToString().Should().Contain("tag=Unit/v.1.3.20");
        (await this.Repositories.GitAsync(this.Remote, "for-each-ref", "--format=%(refname) %(objecttype)", "refs/versioneer/", "refs/tags/")).Should().Be("refs/tags/Unit/v.1.3.20 tag");
    }

    private static CompleteOptions Options(string? version, string? outcome) =>
        new(new ServerOptions(), version, PublishOutcome: outcome, OutputFormats: [Formats]);

    private async Task<string> ReserveAsync(NuGetVersion version, string run, int? attempt, string tagPattern = ReleaseNaming.DefaultTagPattern)
    {
        var store = new GitReleaseStore(this.Work, ReleaseNaming.Create(tagPattern, null, null), new GitRepositoryHistory(this.Work), new TaggerIdentity(_ => null, () => Now), this.Repositories.Environment);
        var reserved = await store.ReserveAsync(version, this.Commit, new MarkerTrailers(run, attempt, null, null, "production", "none"), CancellationToken.None);
        return reserved.Should().BeOfType<ReserveResult.Created>().Subject.ObjectId;
    }

    private async Task AssertReleasedAsync()
    {
        (await this.Repositories.GitAsync(this.Remote, "for-each-ref", "--format=%(refname) %(objecttype)", "refs/versioneer/", "refs/tags/")).Should().Be($"{TagRef} tag");
        (await this.Repositories.GitAsync(this.Remote, "rev-parse", TagRef + "^{commit}")).Should().Be(this.Commit);
        var message = await this.Repositories.GitAsync(this.Remote, "for-each-ref", "--format=%(contents)", TagRef);
        message.Should().StartWith("1.3.20\n\n").And.Contain($"Versioneer-Run: {Run7}").And.Contain("Versioneer-Stage: production");
        (await this.Repositories.RunGitAsync(this.Work, "rev-parse", "--verify", "--quiet", MarkerRef)).ExitCode.Should().NotBe(0, "the local marker is deleted too");
        (await this.Repositories.GitAsync(this.Work, "rev-parse", TagRef + "^{commit}")).Should().Be(this.Commit, "later steps of the job see the tag");
    }

    private (CommandContext Context, StringWriter Output, StringWriter Error) Context(string? runId, string? attempt)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        if (runId != null)
        {
            variables["GITHUB_ACTIONS"] = "true";
            variables["GITHUB_REF"] = "refs/heads/main";
            variables["GITHUB_RUN_ID"] = runId;
            variables["GITHUB_SERVER_URL"] = "https://github.com";
            variables["GITHUB_REPOSITORY"] = Repository;
            if (attempt != null)
            {
                variables["GITHUB_RUN_ATTEMPT"] = attempt;
            }
        }

        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CommandContext
        {
            Out = output,
            Error = error,
            Environment = variables.GetValueOrDefault,
            WorkingDirectory = this.Work,
            UtcNow = () => Now,
            ReleaseStores = settings =>
            {
                var history = new GitRepositoryHistory(settings.Directory);
                return (history, new GitReleaseStore(settings.Directory, settings.Naming, history, new TaggerIdentity(variables.GetValueOrDefault, () => Now), this.Repositories.Environment));
            },
        };
        return (context, output, error);
    }
}
