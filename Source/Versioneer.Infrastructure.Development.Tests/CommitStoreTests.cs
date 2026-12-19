// --------------------------------------------------------------------------------------------------------------------
// <copyright file="CommitStoreTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using NuGet.Versioning;
using TUnit.Core;
using Versioneer.Development.Testing;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Versioning;
using Versioneer.Infrastructure.Feeds;
using Versioneer.Infrastructure.Packages;

/// <summary>Commits of versions and the list of releases against PostgreSQL (ADR 0021).</summary>
[ClassDataSource<MigratedDatabaseFixture>(Shared = SharedType.PerClass)]
public sealed class CommitStoreTests
{
    private const string Actor = "test";
    private const string CommitA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string CommitB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string CommitC = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
    private const string CommitD = "dddddddddddddddddddddddddddddddddddddddd";
    private readonly MigratedDatabaseFixture fixture;

    public CommitStoreTests(MigratedDatabaseFixture fixture)
    {
        this.fixture = fixture;
    }

    private PackageStore Store => new(this.fixture.DataSource);

    private NextVersionService Service => new(new PostgresVersionStore(this.fixture.DataSource), EcosystemRegistry.Default);

    [Test]
    [RequiresPostgres]
    public async Task Commit_is_stored_with_the_allocation_and_a_rerun_gets_it_back()
    {
        var first = await this.NextAsync(Stable("Commit.Stored", "1.0") with { Commit = CommitA.ToUpperInvariant(), RunIdentity = "run-1" });
        var rerun = await this.NextAsync(Stable("Commit.Stored", "1.0") with { RunIdentity = "run-1" });
        var recorded = await this.Service.RecordAsync(new RecordVersionRequest("nuget", "Commit.Stored", "1.0.5", Commit: CommitB), CancellationToken.None);
        var preview = await this.NextAsync(Stable("Commit.Stored", null) with { Stage = "dev", IsStable = false, Commit = CommitB });
        var package = (await this.Store.FindAsync(Key("Commit.Stored"), CancellationToken.None))!;

        var listed = await this.Store.ListVersionsAsync(package.Id, null, null, null, 10, CancellationToken.None);
        var lookup = await this.Store.FindVersionAsync(package.Id, NuGetVersion.Parse("1.0.0"), CancellationToken.None);

        first.Commit.Should().Be(CommitA);
        rerun.Reused.Should().BeTrue();
        rerun.Commit.Should().Be(CommitA);
        recorded.Commit.Should().Be(CommitB);
        preview.Commit.Should().BeNull("prereleases aren't recorded");
        listed.Select(x => (x.Version, x.Commit)).Should().Equal(("1.0.5", CommitB), ("1.0.0", CommitA));
        listed.Should().OnlyContain(x => x.AllocationId == x.Id && !x.Seen);
        lookup!.Allocation!.Commit.Should().Be(CommitA);
    }

    [Test]
    [RequiresPostgres]
    public async Task Releases_list_allocations_and_imports_with_commits_and_seen_newest_version_first()
    {
        await this.NextAsync(Stable("Commit.Listed", "1.0") with { Commit = CommitA });
        await this.NextAsync(Stable("Commit.Listed", "1.1"));
        await this.NextAsync(Stable("Commit.Listed", "1.2") with { Commit = CommitB });
        var git = new ImportSource(ImportSource.Git, null, null);
        var imported = await this.Store.ImportAsync(
            Key("Commit.Listed"),
            new NuGetEcosystem(),
            null,
            git,
            [new("0.9.0", Commit: CommitC), new("1.1.0", Commit: CommitD), new("2.0.0-beta.1", Commit: CommitD), new("0.8.0"), new("0.7.0", Commit: "abc123")],
            Actor,
            CancellationToken.None);
        var package = (await this.Store.FindAsync(Key("Commit.Listed"), CancellationToken.None))!;

        var stableWithCommit = await this.Store.ListReleasesAsync(package.Id, package.Scheme, true, true, 100, CancellationToken.None);
        var withCommit = await this.Store.ListReleasesAsync(package.Id, package.Scheme, false, true, 100, CancellationToken.None);
        var stable = await this.Store.ListReleasesAsync(package.Id, package.Scheme, true, false, 2, CancellationToken.None);

        imported.Skipped.Should().ContainSingle().Which.Reason.Should().Be("InvalidCommit");
        stableWithCommit.Select(x => (x.Version, x.Commit, x.Seen, x.Status)).Should().Equal(
            ("1.2.0", CommitB, false, "allocated"),
            ("1.1.0", CommitD, true, "allocated"),
            ("1.0.0", CommitA, false, "allocated"),
            ("0.9.0", CommitC, true, "observed"));
        stableWithCommit[1].AllocationId.Should().NotBeNull("the allocation takes the commit the import of the same version knows");
        stableWithCommit[3].Should().Match<VersionEntry>(x => x.AllocationId == null && x.Id == 0 && x.Line == "0.9");
        withCommit.Select(x => x.Version).Should().StartWith("2.0.0-beta.1");
        stable.Select(x => x.Version).Should().Equal("1.2.0", "1.1.0");
    }

    [Test]
    [RequiresPostgres]
    public async Task Reimport_adds_a_commit_and_a_missing_one_keeps_it()
    {
        var git = new ImportSource(ImportSource.Git, null, null);
        await this.Store.ImportAsync(Key("Commit.Reimport"), new NuGetEcosystem(), null, git, [new("1.0.0")], Actor, CancellationToken.None);
        var added = await this.Store.ImportAsync(Key("Commit.Reimport"), new NuGetEcosystem(), null, git, [new("1.0.0", Commit: CommitA)], Actor, CancellationToken.None);
        await this.Store.ImportAsync(Key("Commit.Reimport"), new NuGetEcosystem(), null, git, [new("1.0.0")], Actor, CancellationToken.None);
        var package = (await this.Store.FindAsync(Key("Commit.Reimport"), CancellationToken.None))!;

        var releases = await this.Store.ListReleasesAsync(package.Id, package.Scheme, true, true, 10, CancellationToken.None);

        added.AlreadyKnown.Should().Be(1);
        releases.Should().ContainSingle().Which.Commit.Should().Be(CommitA);
    }

    [Test]
    [RequiresPostgres]
    public async Task With_expected_feeds_only_versions_on_them_are_seen_and_the_first_import_decides_a_commit()
    {
        var key = Key("Commit.Seen");
        await this.NextAsync(Stable("Commit.Seen", "1.2") with { Commit = CommitD });
        await new FeedStore(this.fixture.DataSource).SetExpectedAsync(key, [ExpectedFeed.NuGetOrg], Actor, CancellationToken.None);
        var git = new ImportSource(ImportSource.Git, null, null);
        var fork = new ImportSource(ImportSource.Git, "https://example.com/fork.git", null);
        var nuget = new ImportSource("nuget-v3", "https://api.nuget.org/v3/index.json", null);
        await this.Store.ImportAsync(key, new NuGetEcosystem(), null, git, [new("1.0.0", Commit: CommitA), new("1.1.0", Commit: CommitB), new("1.2.0", Commit: CommitD)], Actor, CancellationToken.None);
        await this.Store.ImportAsync(key, new NuGetEcosystem(), null, fork, [new("1.1.0", Commit: CommitC)], Actor, CancellationToken.None);
        await this.Store.ImportAsync(key, new NuGetEcosystem(), null, nuget, [new("1.0.0")], Actor, CancellationToken.None);
        var package = (await this.Store.FindAsync(key, CancellationToken.None))!;

        var releases = await this.Store.ListReleasesAsync(package.Id, package.Scheme, true, true, 10, CancellationToken.None);
        var allocations = await this.Store.ListVersionsAsync(package.Id, null, null, null, 10, CancellationToken.None);

        releases.Select(x => (x.Version, x.Commit, x.Seen)).Should().Equal(
            ("1.2.0", CommitD, false),
            ("1.1.0", CommitB, false),
            ("1.0.0", CommitA, true));
        allocations.Should().ContainSingle().Which.Seen.Should().BeFalse("a git tag doesn't show that the version was pushed");
    }

    [Test]
    [RequiresPostgres]
    public async Task Stable_releases_are_limited_by_version_not_by_allocation()
    {
        await this.NextAsync(Stable("Commit.Limited", "2.0") with { Commit = CommitA });
        await this.NextAsync(Stable("Commit.Limited", "1.0") with { Commit = CommitB });
        await this.NextAsync(Stable("Commit.Limited", "10.0") with { Commit = CommitD });
        await this.Store.ImportAsync(Key("Commit.Limited"), new NuGetEcosystem(), null, new ImportSource(ImportSource.Git, null, null), [new("9.0.0", Commit: CommitC), new("3.0.0")], Actor, CancellationToken.None);
        var package = (await this.Store.FindAsync(Key("Commit.Limited"), CancellationToken.None))!;

        var newest = await this.Store.ListReleasesAsync(package.Id, package.Scheme, true, true, 2, CancellationToken.None);
        var all = await this.Store.ListReleasesAsync(package.Id, package.Scheme, true, false, 10, CancellationToken.None);

        newest.Select(x => x.Version).Should().Equal("10.0.0", "9.0.0");
        all.Select(x => x.Version).Should().Equal("10.0.0", "9.0.0", "3.0.0", "2.0.0", "1.0.0");
    }

    private static PackageKey Key(string name) => new("nuget", name, name.ToLowerInvariant());

    private static NextVersionRequest Stable(string name, string? baseVersion) =>
        new("nuget", name, "three-part", baseVersion, Bump.None, "production", true);

    private Task<NextVersionResult> NextAsync(NextVersionRequest request) => this.Service.NextAsync(request, CancellationToken.None);
}
