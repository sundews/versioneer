// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedStoreTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using NuGet.Versioning;
using TUnit.Core;
using Versioneer.Development.Testing;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Management;
using Versioneer.Domain.Versioning;
using Versioneer.Infrastructure.Accounts;
using Versioneer.Infrastructure.Feeds;
using Versioneer.Infrastructure.Packages;

/// <summary>Expected feeds, observations from the watcher, feed statuses and check jobs against PostgreSQL (ADR 0017).</summary>
[ClassDataSource<MigratedDatabaseFixture>(Shared = SharedType.PerClass)]
public sealed class FeedStoreTests
{
    private const string Actor = "test";
    private static readonly ExpectedFeed Npm = new("npm", "https://registry.npmjs.org/", "@acme/tool", ["production"]);
    private readonly MigratedDatabaseFixture fixture;

    public FeedStoreTests(MigratedDatabaseFixture fixture)
    {
        this.fixture = fixture;
    }

    private FeedStore Feeds => new(this.fixture.DataSource);

    private PackageStore Packages => new(this.fixture.DataSource);

    private JobStore Jobs => new(this.fixture.DataSource);

    private NextVersionService Service => new(new PostgresVersionStore(this.fixture.DataSource), EcosystemRegistry.Default);

    [Test]
    [RequiresPostgres]
    public async Task Expected_feeds_are_replaced_as_a_whole_and_keep_the_package_flag_in_step()
    {
        var key = Key("Feeds.Set");
        await this.Packages.CreateAsync(key, null, null, false, Actor, CancellationToken.None);

        var first = await this.Feeds.SetExpectedAsync(key, [ExpectedFeed.NuGetOrg, Npm], Actor, CancellationToken.None);
        var withFeeds = (await this.Packages.FindAsync(key, CancellationToken.None))!;
        var replaced = await this.Feeds.SetExpectedAsync(key, [Npm with { Stages = ["production", "staging"] }], Actor, CancellationToken.None);
        var listed = await this.Feeds.ListExpectedAsync(withFeeds.Id, CancellationToken.None);
        var cleared = await this.Feeds.SetExpectedAsync(key, [], Actor, CancellationToken.None);
        var withoutFeeds = (await this.Packages.FindAsync(key, CancellationToken.None))!;
        var audit = await new AuditLog(this.fixture.DataSource).ListAsync(key.ToString(), 10, CancellationToken.None);

        first.Select(x => x.Feed).Should().Equal("npm:https://registry.npmjs.org/#@acme/tool", "nuget-v3:https://api.nuget.org/v3/index.json");
        first.Select(x => x.Feed).Should().Contain(new ImportSource("nuget-v3", "https://api.nuget.org/v3/index.json", null).FeedId);
        first.Single(x => x.Type == "nuget-v3").Stages.Should().BeNull("no stages means every stage");
        withFeeds.HasExpectedFeed.Should().BeTrue();
        replaced.Should().ContainSingle();
        listed.Single().Stages.Should().Equal("production", "staging");
        listed.Single().Name.Should().Be("@acme/tool");
        cleared.Should().BeEmpty();
        withoutFeeds.HasExpectedFeed.Should().BeFalse();
        audit.Where(x => x.Action == "package.feeds-set").Should().HaveCount(3);
        audit[0].Details.Should().Be("{\"feeds\":\"\"}");
    }

    [Test]
    [RequiresPostgres]
    public async Task Invalid_feed_lists_and_unknown_packages_are_rejected()
    {
        var key = Key("Feeds.Invalid");
        await this.Packages.CreateAsync(key, null, null, false, Actor, CancellationToken.None);

        var twice = () => this.Feeds.SetExpectedAsync(key, [ExpectedFeed.NuGetOrg, ExpectedFeed.NuGetOrg with { Stages = ["x"] }], Actor, CancellationToken.None);
        var git = () => this.Feeds.SetExpectedAsync(key, [new ExpectedFeed("git", "https://example.com/repo.git")], Actor, CancellationToken.None);
        var credentials = () => this.Feeds.SetExpectedAsync(key, [new ExpectedFeed("npm", "https://user:secret@registry.example.com/")], Actor, CancellationToken.None);
        var noStages = () => this.Feeds.SetExpectedAsync(key, [ExpectedFeed.NuGetOrg with { Stages = [] }], Actor, CancellationToken.None);
        var missing = () => this.Feeds.SetExpectedAsync(Key("Feeds.Missing"), [ExpectedFeed.NuGetOrg], Actor, CancellationToken.None);

        (await twice.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.InvalidRequest);
        (await git.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.InvalidRequest);
        (await credentials.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.InvalidRequest);
        (await noStages.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.InvalidRequest);
        (await missing.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.PackageNotFound);
    }

    [Test]
    [RequiresPostgres]
    public async Task Default_feeds_are_only_added_to_a_package_without_feeds()
    {
        var fresh = Key("Feeds.Default");
        var configured = Key("Feeds.Configured");
        await this.Packages.CreateAsync(fresh, null, null, false, Actor, CancellationToken.None);
        await this.Packages.CreateAsync(configured, null, null, false, Actor, CancellationToken.None);
        await this.Feeds.SetExpectedAsync(configured, [Npm], Actor, CancellationToken.None);

        var added = await this.Feeds.AddDefaultExpectedAsync(fresh, [ExpectedFeed.NuGetOrg], Actor, CancellationToken.None);
        var again = await this.Feeds.AddDefaultExpectedAsync(fresh, [ExpectedFeed.NuGetOrg], Actor, CancellationToken.None);
        var notReplaced = await this.Feeds.AddDefaultExpectedAsync(configured, [ExpectedFeed.NuGetOrg], Actor, CancellationToken.None);
        var freshPackage = (await this.Packages.FindAsync(fresh, CancellationToken.None))!;
        var configuredPackage = (await this.Packages.FindAsync(configured, CancellationToken.None))!;

        added.Should().BeTrue();
        again.Should().BeFalse();
        notReplaced.Should().BeFalse();
        freshPackage.HasExpectedFeed.Should().BeTrue();
        (await this.Feeds.ListExpectedAsync(freshPackage.Id, CancellationToken.None)).Should().Equal(ExpectedFeed.NuGetOrg);
        (await this.Feeds.ListExpectedAsync(configuredPackage.Id, CancellationToken.None)).Select(x => x.Feed).Should().Equal(Npm.Feed);
    }

    [Test]
    [RequiresPostgres]
    public async Task Observations_are_recorded_quietly_with_import_semantics()
    {
        var key = Key("Feeds.Observed");
        var package = await this.Packages.CreateAsync(key, null, null, false, Actor, CancellationToken.None);
        var feed = ExpectedFeed.NuGetOrg.Feed;
        var published = new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        var first = await this.Feeds.RecordObservationsAsync(package.Id, new NuGetEcosystem(), feed, [new("1.0.0", "listed", published), new("1.0.1"), new("nope"), new("1.0.2", "gone")], CancellationToken.None);
        var second = await this.Feeds.RecordObservationsAsync(package.Id, new NuGetEcosystem(), feed, [new("1.0.0", "yanked"), new("1.0.1"), new("1.1.0")], CancellationToken.None);
        var lookup = await this.Packages.FindVersionAsync(package.Id, NuGetVersion.Parse("1.0.0"), CancellationToken.None);
        var audit = await new AuditLog(this.fixture.DataSource).ListAsync(key.ToString(), 10, CancellationToken.None);
        var missing = () => this.Feeds.RecordObservationsAsync(-1, new NuGetEcosystem(), feed, [new("1.0.0")], CancellationToken.None);

        first.New.Should().Be(2);
        first.Known.Should().Be(0);
        first.Skipped.Should().BeEquivalentTo([new SkippedVersion("nope", "InvalidVersion"), new SkippedVersion("1.0.2", "InvalidState")]);
        second.New.Should().Be(1, "only 1.1.0 is new");
        second.Known.Should().Be(2);
        lookup!.Status.Should().Be("observed");
        lookup.Feeds.Should().Equal(feed);
        audit.Select(x => x.Action).Should().Equal(["package.created"], "the watcher's observations aren't audited per run");
        (await missing.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.PackageNotFound);
    }

    [Test]
    [RequiresPostgres]
    public async Task Version_lookup_tells_never_seen_from_known()
    {
        await this.Service.NextAsync(Stable("Feeds.Lookup", "three-part", "1.0", "production"), CancellationToken.None);
        var package = (await this.Packages.FindAsync(Key("Feeds.Lookup"), CancellationToken.None))!;

        var allocated = await this.Packages.FindVersionAsync(package.Id, NuGetVersion.Parse("1.0.0"), CancellationToken.None);
        var neverSeen = await this.Packages.FindVersionAsync(package.Id, NuGetVersion.Parse("9.9.9"), CancellationToken.None);
        var legacy = await this.Packages.GetVersionAsync(package.Id, NuGetVersion.Parse("9.9.9"), CancellationToken.None);

        allocated!.Status.Should().Be("allocated");
        neverSeen.Should().BeNull();
        legacy.Status.Should().Be("unknown");
    }

    [Test]
    [RequiresPostgres]
    public async Task A_stable_allocation_enqueues_a_check_only_for_a_stage_with_an_expected_feed()
    {
        var key = Key("Feeds.Check");
        await this.Service.NextAsync(Stable("Feeds.Check", "three-part", "1.0", "production"), CancellationToken.None);
        var package = (await this.Packages.FindAsync(key, CancellationToken.None))!;
        var beforeFeeds = await this.Jobs.ListAsync(package.Id, CancellationToken.None);
        await this.Feeds.SetExpectedAsync(key, [ExpectedFeed.NuGetOrg with { Stages = ["production"] }], Actor, CancellationToken.None);

        var production = await this.Service.NextAsync(Stable("Feeds.Check", null, null, "production"), CancellationToken.None);
        var staging = await this.Service.NextAsync(Stable("Feeds.Check", null, null, "staging"), CancellationToken.None);
        var prerelease = await this.Service.NextAsync(Stable("Feeds.Check", null, null, "dev") with { IsStable = false }, CancellationToken.None);
        var jobs = await this.Jobs.ListAsync(package.Id, CancellationToken.None);
        var allocation = (await this.Feeds.GetAllocationAsync(jobs.Single().AllocationId!.Value, CancellationToken.None))!;

        beforeFeeds.Should().BeEmpty("a package without expected feeds has nothing to check");
        staging.Allocated.Should().BeTrue();
        prerelease.Allocated.Should().BeFalse();
        jobs.Should().ContainSingle("staging has no expected feed and prereleases aren't allocated");
        jobs[0].Kind.Should().Be(JobKind.Check);
        jobs[0].Key.Should().BeNull();
        jobs[0].Attempts.Should().Be(0);
        allocation.FullVersion.Should().Be(production.Version);
        allocation.Stage.Should().Be("production");
        allocation.Ecosystem.Should().Be("nuget");
        allocation.PackageName.Should().Be("Feeds.Check");
        allocation.Status.Should().Be(FeedStatus.Allocated);
        jobs[0].RunAt.Should().Be(allocation.CreatedAt.AddMinutes(1));
    }

    [Test]
    [RequiresPostgres]
    public async Task Allocations_observed_on_an_expected_feed_for_their_stage_are_marked_seen()
    {
        var key = Key("Feeds.Seen");
        await this.Service.NextAsync(Stable("Feeds.Seen", "three-part", "2.0", "production"), CancellationToken.None);
        var package = (await this.Packages.FindAsync(key, CancellationToken.None))!;
        await this.Service.NextAsync(Stable("Feeds.Seen", null, null, "staging"), CancellationToken.None);
        await this.Service.NextAsync(Stable("Feeds.Seen", null, null, "production"), CancellationToken.None);
        await this.Service.NextAsync(Stable("Feeds.Seen", null, null, "production"), CancellationToken.None);
        await this.Feeds.SetExpectedAsync(key, [ExpectedFeed.NuGetOrg with { Stages = ["production"] }], Actor, CancellationToken.None);
        var versions = (await this.Packages.ListVersionsAsync(package.Id, null, null, null, 10, CancellationToken.None)).ToDictionary(x => x.Version, x => x.Id);

        // 2.0.0 and 2.0.1 on the expected feed (2.0.1 is staging's, which isn't expected there), 2.0.2 only imported
        // from elsewhere, 2.0.3 nowhere.
        await this.Feeds.RecordObservationsAsync(package.Id, new NuGetEcosystem(), ExpectedFeed.NuGetOrg.Feed, [new("2.0.0", "unlisted"), new("2.0.1")], CancellationToken.None);
        await this.Feeds.RecordObservationsAsync(package.Id, new NuGetEcosystem(), "file:", [new("2.0.2")], CancellationToken.None);
        await this.Feeds.SetFeedStatusAsync(versions["2.0.0"], FeedStatus.Gap, CancellationToken.None);
        var marked = await this.Feeds.MarkSeenAsync(package.Id, CancellationToken.None);
        var again = await this.Feeds.MarkSeenAsync(package.Id, CancellationToken.None);
        var stays = await this.Feeds.SetFeedStatusAsync(versions["2.0.0"], FeedStatus.Gap, CancellationToken.None);
        var gap = await this.Feeds.SetFeedStatusAsync(versions["2.0.3"], FeedStatus.Gap, CancellationToken.None);
        var missing = await this.Feeds.SetFeedStatusAsync(-1, FeedStatus.Seen, CancellationToken.None);
        var seen = (await this.Feeds.GetAllocationAsync(versions["2.0.0"], CancellationToken.None))!;
        var staging = (await this.Feeds.GetAllocationAsync(versions["2.0.1"], CancellationToken.None))!;
        var imported = (await this.Feeds.GetAllocationAsync(versions["2.0.2"], CancellationToken.None))!;
        var notSeen = (await this.Feeds.GetAllocationAsync(versions["2.0.3"], CancellationToken.None))!;
        var invalid = () => this.Feeds.SetFeedStatusAsync(versions["2.0.3"], "lost", CancellationToken.None);

        marked.Should().Be(1, "a gap that turns up on the feed is seen too");
        again.Should().Be(0);
        stays.Should().Be(FeedStatus.Seen, "a version that was on a feed was published");
        seen.Status.Should().Be(FeedStatus.Seen);
        seen.FeedSeenAt.Should().NotBeNull();
        seen.FeedCheckedAt.Should().NotBeNull();
        staging.Status.Should().Be(FeedStatus.Allocated, "the feed isn't expected to have staging's versions");
        imported.Status.Should().Be(FeedStatus.Allocated, "an import from elsewhere isn't an expected feed");
        gap.Should().Be(FeedStatus.Gap);
        notSeen.Status.Should().Be(FeedStatus.Gap);
        notSeen.FeedCheckedAt.Should().NotBeNull();
        notSeen.FeedSeenAt.Should().BeNull();
        missing.Should().BeNull();
        await invalid.Should().ThrowAsync<ArgumentException>();
    }

    [Test]
    [RequiresPostgres]
    public async Task Only_observations_on_an_expected_feed_make_a_stable_version_seen()
    {
        var key = Key("Feeds.StableSeen");
        await this.Service.NextAsync(Stable("Feeds.StableSeen", "three-part", "3.0", "production"), CancellationToken.None);
        var package = (await this.Packages.FindAsync(key, CancellationToken.None))!;
        await this.Feeds.SetExpectedAsync(key, [ExpectedFeed.NuGetOrg with { Stages = ["production"] }], Actor, CancellationToken.None);
        var line = new Line(3, 0, null);

        await this.Packages.ImportAsync(key, new NuGetEcosystem(), null, new ImportSource("git", null, null), [new("3.0.0")], Actor, CancellationToken.None);
        var fromGit = await this.IsStableVersionSeenAsync(package.Id, line);
        await this.Feeds.RecordObservationsAsync(package.Id, new NuGetEcosystem(), ExpectedFeed.NuGetOrg.Feed, [new("3.0.0-rc.1")], CancellationToken.None);
        var prerelease = await this.IsStableVersionSeenAsync(package.Id, line);
        await this.Feeds.RecordObservationsAsync(package.Id, new NuGetEcosystem(), ExpectedFeed.NuGetOrg.Feed, [new("3.0.0", "yanked")], CancellationToken.None);
        var fromFeed = await this.IsStableVersionSeenAsync(package.Id, line);

        fromGit.Should().BeFalse("git tags aren't an expected feed");
        prerelease.Should().BeFalse();
        fromFeed.Should().BeTrue("a yanked version was published");
    }

    private static PackageKey Key(string name) => new("nuget", name, name.ToLowerInvariant());

    private static NextVersionRequest Stable(string name, string? scheme, string? baseVersion, string stage) =>
        new("nuget", name, scheme, baseVersion, Bump.None, stage, true);

    private async Task<bool> IsStableVersionSeenAsync(long packageId, Line line)
    {
        await using var session = await new PostgresVersionStore(this.fixture.DataSource).BeginAsync(CancellationToken.None);
        return await session.IsStableVersionSeenAsync(packageId, line, CancellationToken.None);
    }
}
