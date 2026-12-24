// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PushPorcelainTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Client.ReleaseStore;

/// <summary>
/// <c>git push --porcelain</c> output. The lines are copied from git 2.56 pushing to a local bare repository; git writes
/// <c>Done</c> only after a successful push on older versions, so it is never required.
/// </summary>
public sealed class PushPorcelainTests
{
    private const string Marker = "refs/versioneer/pending/v.1.0.0";
    private const string Oid = "e127c3cf79c31e70036db99e55089852bf61c80f";

    [Test]
    public async Task A_new_ref_is_created()
    {
        var statuses = PushPorcelain.Parse($"To ../remote.git\n*\t{Oid}:{Marker}\t[new reference]\nDone\n");

        statuses.Should().Equal(new PushRefStatus('*', Oid, Marker, "[new reference]"));
        statuses[0].Succeeded.Should().BeTrue();
        statuses[0].IsTaken.Should().BeFalse();
        await Task.CompletedTask;
    }

    [Test]
    public async Task The_same_object_again_is_up_to_date()
    {
        var status = PushPorcelain.Find(PushPorcelain.Parse($"To ../remote.git\r\n=\t{Oid}:{Marker}\t[up to date]\r\nDone\r\n"), Marker);

        status.Should().Be(new PushRefStatus('=', Oid, Marker, "[up to date]"));
        status!.Succeeded.Should().BeTrue();
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("[rejected] (stale info)")]
    [Arguments("[rejected] (fetch first)")]
    [Arguments("[rejected] (already exists)")]
    public async Task A_create_only_push_onto_an_existing_ref_is_taken_without_Done(string summary)
    {
        var status = PushPorcelain.Find(PushPorcelain.Parse($"To ../remote.git\n!\tb2131848480009013f3313b6dfb440d70136dde3:{Marker}\t{summary}\n"), Marker);

        status!.Flag.Should().Be('!');
        status.Succeeded.Should().BeFalse();
        status.IsTaken.Should().BeTrue();
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("[remote rejected] (deny updating a hidden ref)", "deny updating a hidden ref")]
    [Arguments("[rejected] (non-fast-forward)", "non-fast-forward")]
    [Arguments("[remote failure] (remote failed to report status)", "remote failed to report status")]
    public async Task Other_rejections_are_refusals_with_a_reason_not_taken(string summary, string reason)
    {
        var status = PushPorcelain.Parse($"To ../remote.git\n!\t{Oid}:refs/hidden/x\t{summary}\nDone\n")[0];

        status.IsTaken.Should().BeFalse();
        status.Succeeded.Should().BeFalse();
        status.Reason.Should().Be(reason);
        await Task.CompletedTask;
    }

    [Test]
    public async Task Deletions_forced_and_fast_forward_updates_are_read()
    {
        var statuses = PushPorcelain.Parse(
            $"To ../remote.git\n-\t:{Marker}\t[deleted]\n+\tHEAD~1:refs/heads/main\ta62126a...b98ddf9 (forced update)\n \trefs/heads/main:refs/heads/main\tb98ddf9..a62126a\nDone\n");

        statuses.Should().Equal(
            new PushRefStatus('-', string.Empty, Marker, "[deleted]"),
            new PushRefStatus('+', "HEAD~1", "refs/heads/main", "a62126a...b98ddf9 (forced update)"),
            new PushRefStatus(' ', "refs/heads/main", "refs/heads/main", "b98ddf9..a62126a"));
        statuses.Should().OnlyContain(x => x.Succeeded);
        await Task.CompletedTask;
    }

    [Test]
    public async Task Lines_before_To_and_unknown_lines_are_ignored_and_a_ref_without_a_line_is_not_found()
    {
        var statuses = PushPorcelain.Parse(
            $"*\t{Oid}:refs/before/to\t[new reference]\nTo https://example.com/repo.git\nremote: hello\n?\tx:y\tz\n*\tno-colon\t[new reference]\n*\t{Oid}:{Marker}\n*\t{Oid}:refs/tags/v.1.0.0\t[new tag]\nDone\n");

        statuses.Should().Equal(new PushRefStatus('*', Oid, "refs/tags/v.1.0.0", "[new tag]"));
        PushPorcelain.Find(statuses, Marker).Should().BeNull("a ref without a status line failed");
        PushPorcelain.Parse(string.Empty).Should().BeEmpty();
        PushPorcelain.Parse(null).Should().BeEmpty();
        await Task.CompletedTask;
    }
}
