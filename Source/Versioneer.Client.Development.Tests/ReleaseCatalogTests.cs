// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseCatalogTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using NuGet.Versioning;
using TUnit.Core;
using Versioneer.Client.ReleaseStore;
using Versioneer.Client.Runs;
using Versioneer.Domain.Versioning;

/// <summary>The release tags and pending markers of a package, one entry per version.</summary>
public sealed class ReleaseCatalogTests
{
    private const string A = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string B = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string C = "cccccccccccccccccccccccccccccccccccccccc";
    private const string Run = "github.com/owner/repo/1";

    [Test]
    public async Task The_base_is_the_highest_entry_on_the_history_and_every_entry_is_taken()
    {
        var catalog = new ReleaseCatalog(
        [
            Tag("1.3.10", A, true),
            Marker("1.3.20", B, true, null),
            Marker("1.4.0", C, false, null),
            Tag("1.2.0", "dddddddddddddddddddddddddddddddddddddddd", true),
        ]);

        catalog.Entries.Select(x => x.Version.ToNormalizedString()).Should().Equal("1.4.0", "1.3.20", "1.3.10", "1.2.0");
        catalog.Base!.Version.ToNormalizedString().Should().Be("1.3.20", "a pending marker on the history counts as the base");
        catalog.Base.Kind.Should().Be(ReleaseRefKind.Pending);
        catalog.Taken.Should().Equal(
            new TakenVersion(NuGetVersion.Parse("1.4.0"), false),
            new TakenVersion(NuGetVersion.Parse("1.3.20"), true),
            new TakenVersion(NuGetVersion.Parse("1.3.10"), true),
            new TakenVersion(NuGetVersion.Parse("1.2.0"), true));
        new ReleaseCatalog([Marker("1.0.0", A, false, null)]).Base.Should().BeNull();
        await Task.CompletedTask;
    }

    [Test]
    public async Task A_tag_beside_a_marker_of_the_same_version_counts_as_the_tag_also_with_an_equivalent_name()
    {
        var trailers = new MarkerTrailers(Run, 1, null, null, "production", "none");
        var catalog = new ReleaseCatalog(
        [
            Marker("1.3.20", B, true, trailers),
            Tag("1.3.20", B, true) with { Trailers = null },
            new ReleaseRef(NuGetVersion.Parse("1.3.1.0"), ReleaseRefKind.Release, "refs/tags/v.1.3.1.0", A, A, null, true),
            Marker("1.3.1", A, true, null),
        ]);

        catalog.Entries.Should().HaveCount(2);
        catalog.Entries[0].Kind.Should().Be(ReleaseRefKind.Release);
        catalog.Entries[0].Trailers.Should().Be(trailers, "a lightweight tag keeps the run its marker names");
        catalog.Entries[1].Kind.Should().Be(ReleaseRefKind.Release);
        catalog.Entries[1].RefName.Should().Be("refs/tags/v.1.3.1.0");
        await Task.CompletedTask;
    }

    [Test]
    public async Task A_run_is_found_by_its_trailer_whatever_the_attempt_highest_version_first()
    {
        var catalog = new ReleaseCatalog(
        [
            Marker("1.3.20", B, false, new MarkerTrailers(Run, 1, null, null, null, null)),
            Tag("1.3.10", A, true) with { Trailers = new MarkerTrailers(Run, 2, null, null, null, null) },
            Marker("1.3.30", C, false, new MarkerTrailers("github.com/owner/repo/2", 1, null, null, null, null)),
        ]);

        catalog.FindRun(new RunIdentity(Run, 3))!.Version.ToNormalizedString().Should().Be("1.3.20");
        catalog.FindRun(new RunIdentity("github.com/owner/repo/9", 1)).Should().BeNull();
        await Task.CompletedTask;
    }

    [Test]
    public async Task Entries_at_a_commit_and_with_commits_are_listed()
    {
        var catalog = new ReleaseCatalog(
        [
            Tag("1.3.10", A, true),
            Marker("1.3.20", A, true, null),
            Marker("1.4.0", null, false, null),
        ]);

        catalog.AtCommit(A.ToUpperInvariant()).Select(x => x.Version.ToNormalizedString()).Should().Equal("1.3.20", "1.3.10");
        catalog.WithCommits.Should().Equal(("1.3.20", A), ("1.3.10", A));
        catalog.Taken.Should().Contain(new TakenVersion(NuGetVersion.Parse("1.4.0"), false), "a marker without a known commit is still taken");
        await Task.CompletedTask;
    }

    private static ReleaseRef Tag(string version, string? commit, bool inHistory) =>
        new(NuGetVersion.Parse(version), ReleaseRefKind.Release, $"refs/tags/v.{version}", "1111111111111111111111111111111111111111", commit, null, inHistory);

    private static ReleaseRef Marker(string version, string? commit, bool inHistory, MarkerTrailers? trailers) =>
        new(NuGetVersion.Parse(version), ReleaseRefKind.Pending, $"refs/versioneer/pending/v.{version}", "2222222222222222222222222222222222222222", commit, trailers, inHistory);
}
