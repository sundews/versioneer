// --------------------------------------------------------------------------------------------------------------------
// <copyright file="NextVersionServiceTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Development.Tests;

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
using Versioneer.Domain.Versioning;

/// <summary>Rules of <see cref="NextVersionService"/> that the shared test-case files don't cover.</summary>
public sealed class NextVersionServiceTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 11, 26, 10, 20, 30, DateTimeKind.Utc);
    private readonly InMemoryVersionStore store = new() { UtcNow = Now };
    private readonly NextVersionService service;

    public NextVersionServiceTests()
    {
        this.service = new NextVersionService(this.store, EcosystemRegistry.Default);
    }

    private static PackageKey Key => new("nuget", "Test.Package", "test.package");

    public void Dispose() => this.store.Dispose();

    [Test]
    public async Task Rerun_of_the_same_run_gets_the_same_version()
    {
        var first = await this.NextAsync(Stable("1.2") with { RunIdentity = "repo-1/run-7" });
        var other = await this.NextAsync(Stable("1.2") with { RunIdentity = "repo-1/run-8" });
        var rerun = await this.NextAsync(Stable("1.2") with { RunIdentity = "repo-1/run-7" });

        first.Version.Should().Be("1.2.0");
        other.Version.Should().Be("1.2.1");
        rerun.Should().Be(first with { Reused = true, LineMoved = false });
    }

    [Test]
    public async Task Rerun_of_a_bump_returns_the_bumped_version_even_after_the_line_moved()
    {
        await this.NextAsync(Stable("1.2"));
        var bumped = await this.NextAsync(Stable(null) with { Bump = Bump.Major, RunIdentity = "run-1" });
        await this.NextAsync(Stable(null) with { Bump = Bump.Major, RunIdentity = "run-2" }); // continues 2.0 within 24 h
        this.store.UtcNow = Now.AddDays(2);
        await this.NextAsync(Stable(null) with { Bump = Bump.Major, RunIdentity = "run-3" }); // a real new major

        var rerun = await this.NextAsync(Stable(null) with { Bump = Bump.Major, RunIdentity = "run-1" });

        bumped.Version.Should().Be("2.0.0");
        rerun.Version.Should().Be("2.0.0");
        rerun.Reused.Should().BeTrue();
        rerun.CurrentLine.Should().Be("3.0");
    }

    [Test]
    public async Task Sequential_stable_requests_get_distinct_increasing_versions_and_leave_gaps_alone()
    {
        var versions = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => this.NextAsync(Stable("1.2"))));

        var parsed = versions.Select(x => NuGetVersion.Parse(x.Version)).ToList();
        parsed.Should().OnlyHaveUniqueItems();
        parsed.Select(x => x.Patch).Order().Should().Equal(Enumerable.Range(0, 20));
    }

    [Test]
    public async Task Prereleases_are_not_allocated_and_do_not_move_the_line()
    {
        await this.NextAsync(Stable("1.2"));

        var prerelease = await this.NextAsync(Prerelease("1.4"));

        prerelease.Version.Should().Be("1.4.0-u20261126-102030-dev");
        prerelease.Allocated.Should().BeFalse();
        prerelease.CurrentLine.Should().Be("1.2");
        this.store.GetAllocations(Key).Should().ContainSingle();
    }

    [Test]
    public async Task Prerelease_timestamps_in_the_same_second_are_pushed_forward()
    {
        var first = await this.NextAsync(Prerelease("1.2"));
        var second = await this.NextAsync(Prerelease("1.2"));
        var third = await this.NextAsync(Prerelease("1.2"));

        first.Version.Should().Be("1.2.0-u20261126-102030-dev");
        second.Version.Should().Be("1.2.0-u20261126-102031-dev");
        third.Version.Should().Be("1.2.0-u20261126-102032-dev");
    }

    [Test]
    public async Task Stable_allocations_are_rate_limited_per_line()
    {
        for (var i = 0; i < 60; i++)
        {
            await this.NextAsync(Stable("1.2"));
        }

        var act = () => this.NextAsync(Stable("1.2"));
        var other = await this.NextAsync(Stable("1.3"));

        (await act.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.RateLimited);
        other.Version.Should().Be("1.3.0");

        this.store.UtcNow = Now.AddHours(1).AddSeconds(1);
        (await this.NextAsync(Stable("1.2"))).Version.Should().Be("1.2.60");
    }

    [Test]
    public async Task Recorded_version_is_counted_at_once()
    {
        await this.NextAsync(Stable("1.2"));

        var recorded = await this.RecordAsync(Record("1.2.9"));

        recorded.Should().Be(new NextVersionResult("1.2.9", "1.2.9", "three-part", "1.2", "1.2", true, false, false));
        (await this.NextAsync(Stable(null))).Version.Should().Be("1.2.10");
    }

    [Test]
    public async Task Recorded_version_above_the_line_moves_it_up_and_below_it_does_not()
    {
        await this.NextAsync(Stable("1.2"));

        var above = await this.RecordAsync(Record("1.5.0") with { Metadata = "abc" });
        var below = await this.RecordAsync(Record("1.1.7"));

        above.FullVersion.Should().Be("1.5.0+abc");
        above.LineMoved.Should().BeTrue();
        below.LineMoved.Should().BeFalse();
        below.CurrentLine.Should().Be("1.5");
        (await this.NextAsync(Stable(null))).Version.Should().Be("1.5.1");
    }

    [Test]
    [Arguments("1.2.0", VersioningError.VersionExists)]
    [Arguments("1.2.0+other", VersioningError.VersionExists)]
    [Arguments("1.2.5-beta", VersioningError.InvalidRequest)]
    [Arguments("1.2.5.1", VersioningError.VersionNotInScheme)]
    [Arguments("not.a.version", VersioningError.InvalidRequest)]
    public async Task Invalid_records_are_rejected(string version, VersioningError expected)
    {
        await this.NextAsync(Stable("1.2"));

        var act = () => this.RecordAsync(Record(version));

        (await act.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(expected);
    }

    [Test]
    public async Task Rerun_of_a_record_gets_the_same_allocation_and_a_run_gets_one_version()
    {
        var first = await this.RecordAsync(Record("1.2.3") with { RunIdentity = "run-1" });

        var rerun = await this.RecordAsync(Record("1.2.3") with { RunIdentity = "run-1" });
        var act = () => this.RecordAsync(Record("1.2.4") with { RunIdentity = "run-1" });

        rerun.Should().Be(first with { Reused = true, LineMoved = false });
        (await act.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.VersionExists);
    }

    [Test]
    [Arguments("2026.11.4", null)]
    [Arguments("2026.12.0", VersioningError.VersionNotInScheme)]
    [Arguments("2026.13.0", VersioningError.VersionNotInScheme)]
    [Arguments("2026.0.1", VersioningError.VersionNotInScheme)]
    public async Task Calendar_records_must_be_a_real_date_and_not_in_the_future(string version, VersioningError? expected)
    {
        var request = Record(version) with { Scheme = "calendar:YYYY.MM.N" };

        if (expected == null)
        {
            (await this.RecordAsync(request)).Line.Should().Be("2026.11");
            (await this.NextAsync(Stable(null) with { Scheme = null })).Version.Should().Be("2026.11.5");
        }
        else
        {
            var act = () => this.RecordAsync(request);
            (await act.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(expected.Value);
        }
    }

    [Test]
    [Arguments("Three-Part")]
    [Arguments(" three-part ")]
    public async Task Scheme_names_are_case_insensitive(string scheme)
    {
        var result = await this.NextAsync(Stable("1.2") with { Scheme = scheme });

        result.Scheme.Should().Be("three-part");
    }

    [Test]
    public async Task Invalid_version_is_rejected_instead_of_returned()
    {
        // spec: prerelease-format/postfix-not-sanitized. SPP returns the version; Versioneer rejects it.
        var request = Prerelease("1.0") with { PrereleaseFormat = "u{DateTime}-{Stage}-{Postfix}", Postfix = "feature/my_thing" };

        var act = () => this.NextAsync(request);

        (await act.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.InvalidVersion);
    }

    [Test]
    public async Task Unknown_placeholder_is_rejected()
    {
        var act = () => this.NextAsync(Prerelease("1.0") with { PrereleaseFormat = "{Branch}" });

        (await act.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.InvalidFormat);
    }

    [Test]
    public async Task Observed_versions_raise_the_counter()
    {
        await this.NextAsync(Stable("1.2"));
        this.store.SeedObservation(Key, NuGetVersion.Parse("1.2.9"));

        (await this.NextAsync(Stable(null))).Version.Should().Be("1.2.10");
    }

    [Test]
    public async Task Repeated_bump_follows_the_24_hour_rule_until_an_expected_feed_has_seen_the_package()
    {
        this.store.SeedPackage(Key, VersioningScheme.ThreePart, null, hasExpectedFeed: true);
        await this.NextAsync(Stable("1.2"));
        var bumped = await this.NextAsync(Stable(null) with { Bump = Bump.Major });
        var retried = await this.NextAsync(Stable(null) with { Bump = Bump.Major });
        this.store.UtcNow = Now.AddHours(25);
        var unseenAfter24Hours = await this.NextAsync(Stable(null) with { Bump = Bump.Major });
        this.store.SeedObservation(Key, NuGetVersion.Parse("1.2.0"));
        this.store.UtcNow = Now.AddHours(60);
        var seenAfter24Hours = await this.NextAsync(Stable(null) with { Bump = Bump.Major });

        bumped.Version.Should().Be("2.0.0");
        retried.Version.Should().Be("2.0.1", "within 24 hours a repeated bump continues the line");
        unseenAfter24Hours.Version.Should().Be("3.0.0", "the feed never saw the package, so it says nothing about 2.0; the 24-hour rule applies");
        seenAfter24Hours.Version.Should().Be("3.0.1", "the feed has seen the package, and nothing in 3.0 is on it: no time limit");
    }

    [Test]
    public async Task Names_are_normalized_per_ecosystem()
    {
        await this.NextAsync(Stable("1.2") with { Name = "Sundew.Base" });

        var differentCase = await this.NextAsync(Stable(null) with { Name = "sundew.base" });

        differentCase.Version.Should().Be("1.2.1");
    }

    [Test]
    [Arguments("nuget", "Not a valid id", "three-part", VersioningError.InvalidPackageName)]
    [Arguments("cobol", "Package", "three-part", VersioningError.UnknownEcosystem)]
    [Arguments("semver", "package", "four-part", VersioningError.SchemeNotSupportedForEcosystem)]
    [Arguments("semver", "package", "calendar:YYYY.MM.DD.N", VersioningError.SchemeNotSupportedForEcosystem)]
    [Arguments("nuget", "Package", "calendar:YYYY.N", VersioningError.InvalidRequest)]
    [Arguments("nuget", "Package", "AutomaticLatestPatch", VersioningError.InvalidRequest)]
    public async Task Invalid_requests_are_rejected(string ecosystem, string name, string scheme, VersioningError expected)
    {
        var act = () => this.NextAsync(Stable("1.2.3") with { Ecosystem = ecosystem, Name = name, Scheme = scheme });

        (await act.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(expected);
    }

    [Test]
    public async Task SemVer_rejects_a_recorded_four_part_version()
    {
        var act = () => this.RecordAsync(Record("1.2.3.4") with { Ecosystem = "semver", Name = "tool" });

        (await act.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.InvalidVersion);
    }

    private static NextVersionRequest Stable(string? baseVersion) =>
        new("nuget", "Test.Package", "three-part", baseVersion, Bump.None, "production", true);

    private static RecordVersionRequest Record(string version) => new("nuget", "Test.Package", version, "three-part");

    private static NextVersionRequest Prerelease(string? baseVersion) => Stable(baseVersion) with { Stage = "dev", IsStable = false };

    private Task<NextVersionResult> NextAsync(NextVersionRequest request) => this.service.NextAsync(request, CancellationToken.None);

    private Task<NextVersionResult> RecordAsync(RecordVersionRequest request) => this.service.RecordAsync(request, CancellationToken.None);
}
