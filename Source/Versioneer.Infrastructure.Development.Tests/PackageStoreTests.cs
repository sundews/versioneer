// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PackageStoreTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Npgsql;
using NuGet.Versioning;
using TUnit.Core;
using Versioneer.Development.Testing;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Management;
using Versioneer.Domain.Names;
using Versioneer.Domain.Versioning;
using Versioneer.Infrastructure.Accounts;
using Versioneer.Infrastructure.Packages;

/// <summary>Package settings, scheme changes, the manual line, lookups and imports against PostgreSQL.</summary>
[ClassDataSource<MigratedDatabaseFixture>(Shared = SharedType.PerClass)]
public sealed class PackageStoreTests
{
    private const string Actor = "test";
    private readonly MigratedDatabaseFixture fixture;

    public PackageStoreTests(MigratedDatabaseFixture fixture)
    {
        this.fixture = fixture;
    }

    private PackageStore Store => new(this.fixture.DataSource);

    private NextVersionService Service => new(new PostgresVersionStore(this.fixture.DataSource), EcosystemRegistry.Default);

    [Test]
    [RequiresPostgres]
    public async Task New_package_takes_the_default_scheme_of_the_most_specific_claim()
    {
        var accounts = new AccountStore(this.fixture.DataSource, ProtectedNameList.Empty);
        var account = await accounts.CreateAccountAsync("defaults", "user", Actor, CancellationToken.None);
        await accounts.AddClaimAsync(account.Id, Pattern("nuget/Defaults*"), VersioningScheme.FourPart, false, Actor, CancellationToken.None);
        await accounts.AddClaimAsync(account.Id, Pattern("nuget/Defaults.Calendar"), null, false, Actor, CancellationToken.None);

        var byNext = await this.Service.NextAsync(new NextVersionRequest("nuget", "Defaults.Tool", null, "1.2.3", Bump.None, "production", true, AccountId: account.Id), CancellationToken.None);
        var created = await this.Store.CreateAsync(Key("Defaults.Calendar"), account.Id, null, false, Actor, CancellationToken.None);

        byNext.Scheme.Should().Be("four-part");
        byNext.Version.Should().Be("1.2.3", "NuGet writes a zero revision as three parts");
        created.Scheme!.Name.Should().Be("four-part", "the exact claim has no default, so the prefix's applies");
        created.AccountName.Should().Be("defaults");
    }

    [Test]
    [RequiresPostgres]
    public async Task Scheme_change_must_continue_above_existing_versions()
    {
        await this.Service.NextAsync(Stable("Change.Scheme", "three-part", "2.4"), CancellationToken.None);

        var noLine = () => this.UpdateAsync(VersioningScheme.FourPart, null);
        (await noLine.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.SchemeChangeRejected);
        var below = () => this.UpdateAsync(VersioningScheme.FourPart, new Line(2, 3, 0));
        (await below.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.SchemeChangeRejected);

        var changed = await this.UpdateAsync(VersioningScheme.FourPart, new Line(2, 5, 0));
        var next = await this.Service.NextAsync(Stable("Change.Scheme", null, null), CancellationToken.None);
        changed.Scheme.Should().Be(VersioningScheme.FourPart);
        next.Version.Should().Be("2.5.0", "NuGet writes a zero revision as three parts");

        var toCalendar = await this.UpdateAsync(VersioningScheme.Parse("calendar:YYYY.MM.N"), null);
        await this.Service.NextAsync(Stable("Change.Scheme", null, null), CancellationToken.None);
        toCalendar.CurrentLine!.Value.Major.Should().Be(DateTime.UtcNow.Year);

        var back = () => this.UpdateAsync(VersioningScheme.ThreePart, new Line(3, 0, null));
        (await back.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.SchemeChangeRejected, "3.0.0 sorts below this year's versions");
    }

    [Test]
    [RequiresPostgres]
    public async Task Patch_step_is_audited_counts_the_next_patches_and_needs_three_part()
    {
        await this.Service.NextAsync(Stable("Step.Three", "three-part", "1.3"), CancellationToken.None);
        await this.Service.NextAsync(Stable("Step.Four", "four-part", "1.3.0"), CancellationToken.None);
        await this.Service.NextAsync(Stable("Step.Calendar", "calendar:YYYY.MM.N", null), CancellationToken.None);
        await this.Store.CreateAsync(Key("Step.None"), null, null, false, Actor, CancellationToken.None);

        var stepped = await this.Store.UpdateAsync(Key("Step.Three"), new PackageUpdate(PatchStep: 10), Actor, CancellationToken.None);
        var next = await this.Service.NextAsync(Stable("Step.Three", null, null), CancellationToken.None);
        var invalid = () => this.Store.UpdateAsync(Key("Step.Three"), new PackageUpdate(PatchStep: 20), Actor, CancellationToken.None);
        var fourPart = () => this.Store.UpdateAsync(Key("Step.Four"), new PackageUpdate(PatchStep: 10), Actor, CancellationToken.None);
        var calendar = () => this.Store.UpdateAsync(Key("Step.Calendar"), new PackageUpdate(PatchStep: 100), Actor, CancellationToken.None);
        var noScheme = () => this.Store.UpdateAsync(Key("Step.None"), new PackageUpdate(PatchStep: 10), Actor, CancellationToken.None);
        var away = () => this.Store.UpdateAsync(Key("Step.Three"), new PackageUpdate(VersioningScheme.FourPart, new Line(2, 0, 0)), Actor, CancellationToken.None);
        var audit = await new AuditLog(this.fixture.DataSource).ListAsync(Key("Step.Three").ToString(), 10, CancellationToken.None);

        stepped.PatchStep.Should().Be(10);
        next.Version.Should().Be("1.3.10");
        (await invalid.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.InvalidRequest);
        (await fourPart.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.InvalidRequest);
        (await calendar.Should().ThrowAsync<ManagementException>()).Which.Message.Should().Contain("needs three-part");
        (await noScheme.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.InvalidRequest);
        (await away.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.SchemeChangeRejected);

        var withScheme = await this.Store.UpdateAsync(Key("Step.None"), new PackageUpdate(VersioningScheme.ThreePart, PatchStep: 100), Actor, CancellationToken.None);
        withScheme.PatchStep.Should().Be(100, "a step above 1 is fine with three-part set in the same update");
        audit.Where(x => x.Action == "package.patch-step").Select(x => x.Details).Should().Equal("{\"patchStep\":\"10\"}");

        var back = await this.Store.UpdateAsync(Key("Step.Three"), new PackageUpdate(VersioningScheme.FourPart, new Line(2, 0, 0), PatchStep: 1), Actor, CancellationToken.None);
        back.Should().Match<PackageInfo>(x => x.PatchStep == 1 && x.Scheme == VersioningScheme.FourPart);
    }

    [Test]
    [RequiresPostgres]
    public async Task Line_can_be_set_by_hand_except_for_calendar_schemes()
    {
        await this.Service.NextAsync(Stable("Manual.Line", "three-part", "1.0"), CancellationToken.None);
        await this.Service.NextAsync(Stable("Manual.Calendar", "calendar:YYYY.MM.N", null), CancellationToken.None);

        var set = await this.Store.SetLineAsync(Key("Manual.Line"), new Line(4, 1, null), Actor, CancellationToken.None);
        var wrongShape = () => this.Store.SetLineAsync(Key("Manual.Line"), new Line(4, 1, 0), Actor, CancellationToken.None);
        var calendar = () => this.Store.SetLineAsync(Key("Manual.Calendar"), new Line(2020, 1, null), Actor, CancellationToken.None);
        var next = await this.Service.NextAsync(Stable("Manual.Line", null, null), CancellationToken.None);

        set.CurrentLine.Should().Be(new Line(4, 1, null));
        (await wrongShape.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.InvalidRequest);
        (await calendar.Should().ThrowAsync<VersioningException>()).Which.Error.Should().Be(VersioningError.OperationNotSupportedForScheme);
        next.Version.Should().Be("4.1.0");
    }

    [Test]
    [RequiresPostgres]
    public async Task Import_is_idempotent_skips_invalid_versions_and_raises_the_counter()
    {
        var source = new ImportSource("nuget-v3", "https://api.nuget.org/v3/index.json", null);
        ImportedVersion[] versions = [new("1.0.0"), new("1.0.1", "unlisted"), new("1.1.0-beta"), new("latest"), new("1.0.2", "gone")];

        var first = await this.Store.ImportAsync(Key("Imported.Pkg"), new NuGetEcosystem(), null, source, versions, Actor, CancellationToken.None);
        var again = await this.Store.ImportAsync(Key("Imported.Pkg"), new NuGetEcosystem(), null, source, versions, Actor, CancellationToken.None);
        var next = await this.Service.NextAsync(Stable("Imported.Pkg", "three-part", "1.0"), CancellationToken.None);
        var package = (await this.Store.FindAsync(Key("Imported.Pkg"), CancellationToken.None))!;
        var lookup = await this.Store.GetVersionAsync(package.Id, NuGetVersion.Parse("1.0.1"), CancellationToken.None);

        first.Imported.Should().Be(3);
        first.Skipped.Should().BeEquivalentTo([new SkippedVersion("latest", "InvalidVersion"), new SkippedVersion("1.0.2", "InvalidState")]);
        first.Line.Should().BeNull("the package has no scheme yet");
        first.SuggestedScheme.Should().Be("three-part");
        again.Imported.Should().Be(0);
        again.AlreadyKnown.Should().Be(3);
        next.Version.Should().Be("1.0.2", "unlisted 1.0.1 is taken");
        lookup.Status.Should().Be("observed");
    }

    [Test]
    [RequiresPostgres]
    public async Task Import_sets_the_line_when_the_package_has_a_scheme_but_no_line()
    {
        await this.Store.CreateAsync(Key("Imported.Line"), null, VersioningScheme.FourPart, false, Actor, CancellationToken.None);

        var result = await this.Store.ImportAsync(
            Key("Imported.Line"),
            new NuGetEcosystem(),
            null,
            new ImportSource("file", null, null),
            [new("1.2.3.4"), new("1.2.4.0"), new("1.3.0.0-rc")],
            Actor,
            CancellationToken.None);

        result.Line.Should().Be("1.2.4");
        result.SuggestedScheme.Should().Be("four-part");
    }

    [Test]
    [RequiresPostgres]
    public async Task Reimport_updates_states_and_publish_times_and_keeps_what_isnt_known()
    {
        var source = new ImportSource("nuget-v3", "https://feed.example.com/v3/index.json", null);
        var published = new DateTime(2024, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var key = Key("Reimported.Pkg");

        var first = await this.ImportAsync(key, source, [new("2.0.0", "listed", published), new("2.0.1", "unlisted", published.AddDays(1)), new("2.0.2")]);
        var before = await this.ObservationsAsync(key);
        var second = await this.ImportAsync(key, source, [new("2.0.0", "yanked"), new("2.0.1"), new("2.0.2", "listed", published.AddDays(2)), new("2.0.3")]);
        var afterChange = await this.ObservationsAsync(key);
        var third = await this.ImportAsync(key, source, [new("2.0.0"), new("2.0.1"), new("2.0.2"), new("2.0.3")]);
        var afterUnknown = await this.ObservationsAsync(key);

        first.Imported.Should().Be(3);
        first.AlreadyKnown.Should().Be(0);
        second.Imported.Should().Be(1, "only 2.0.3 is new");
        second.AlreadyKnown.Should().Be(3, "known versions count as known whether or not they changed");
        third.Imported.Should().Be(0);
        third.AlreadyKnown.Should().Be(4);
        afterChange["2.0.0"].Should().Be(new Observation("yanked", published, before["2.0.0"].FirstSeenAt), "the state changes, and a missing publish time keeps the known one");
        afterChange["2.0.1"].Should().Be(new Observation("unlisted", published.AddDays(1), before["2.0.1"].FirstSeenAt), "an unknown state keeps the known one");
        afterChange["2.0.2"].Should().Be(new Observation("listed", published.AddDays(2), before["2.0.2"].FirstSeenAt), "a publish time is added");
        afterChange["2.0.3"].State.Should().Be("listed", "a new version without a state is listed");
        afterUnknown.Should().BeEquivalentTo(afterChange, "nothing known is overwritten by unknowns");
    }

    [Test]
    [RequiresPostgres]
    public async Task Import_creates_the_package_with_its_claims_default_scheme()
    {
        var accounts = new AccountStore(this.fixture.DataSource, ProtectedNameList.Empty);
        var account = await accounts.CreateAccountAsync("import-defaults", "user", Actor, CancellationToken.None);
        await accounts.AddClaimAsync(account.Id, Pattern("nuget/ImportDefaults*"), VersioningScheme.FourPart, false, Actor, CancellationToken.None);

        var result = await this.Store.ImportAsync(
            Key("ImportDefaults.Tool"),
            new NuGetEcosystem(),
            account.Id,
            new ImportSource("file", null, null),
            [new("3.1.4.1"), new("3.1.5")],
            Actor,
            CancellationToken.None);
        var package = (await this.Store.FindAsync(Key("ImportDefaults.Tool"), CancellationToken.None))!;
        var unclaimed = await this.Store.ImportAsync(Key("Unclaimed.Import"), new NuGetEcosystem(), null, new ImportSource("file", null, null), [new("1.0.0")], Actor, CancellationToken.None);
        var unclaimedPackage = (await this.Store.FindAsync(Key("Unclaimed.Import"), CancellationToken.None))!;

        package.Scheme.Should().Be(VersioningScheme.FourPart);
        package.AccountName.Should().Be("import-defaults");
        result.Line.Should().Be("3.1.5", "a package with a scheme but no line gets the line of its highest version");
        unclaimedPackage.Scheme.Should().BeNull("no claim covers it, and an import never sets the scheme");
        unclaimed.Line.Should().BeNull();
    }

    [Test]
    [RequiresPostgres]
    public async Task Versions_are_listed_newest_first_and_latest_respects_the_line()
    {
        await this.Service.NextAsync(Stable("Listed.Pkg", "three-part", "1.0"), CancellationToken.None);
        await this.Service.NextAsync(Stable("Listed.Pkg", null, "1.0"), CancellationToken.None);
        await this.Service.NextAsync(Stable("Listed.Pkg", null, "2.0"), CancellationToken.None);
        var package = (await this.Store.FindAsync(Key("Listed.Pkg"), CancellationToken.None))!;

        var page = await this.Store.ListVersionsAsync(package.Id, null, null, null, 2, CancellationToken.None);
        var next = await this.Store.ListVersionsAsync(package.Id, null, null, page[^1].Id, 2, CancellationToken.None);
        var latest = await this.Store.GetLatestAsync(package.Id, package.Scheme, null, false, false, CancellationToken.None);
        var latestInLine = await this.Store.GetLatestAsync(package.Id, package.Scheme, new Line(1, 0, null), false, false, CancellationToken.None);

        page.Select(x => x.Version).Should().Equal("2.0.0", "1.0.1");
        next.Select(x => x.Version).Should().Equal("1.0.0");
        latest.Should().Be("2.0.0");
        latestInLine.Should().Be("1.0.1");
    }

    private static PackageKey Key(string name) => new("nuget", name, name.ToLowerInvariant());

    private static NextVersionRequest Stable(string name, string? scheme, string? baseVersion) =>
        new("nuget", name, scheme, baseVersion, Bump.None, "production", true);

    private static ClaimPattern Pattern(string value) =>
        ClaimPattern.TryParse(value, EcosystemRegistry.Default, out var pattern, out var error) ? pattern : throw new FormatException(error);

    private Task<PackageInfo> UpdateAsync(VersioningScheme scheme, Line? line) =>
        this.Store.UpdateAsync(Key("Change.Scheme"), new PackageUpdate(scheme, line), Actor, CancellationToken.None);

    private Task<ImportResult> ImportAsync(PackageKey key, ImportSource source, ImportedVersion[] versions) =>
        this.Store.ImportAsync(key, new NuGetEcosystem(), null, source, versions, Actor, CancellationToken.None);

    /// <summary>Reads a package's observations: normalized version → state, publish time, first seen.</summary>
    private async Task<Dictionary<string, Observation>> ObservationsAsync(PackageKey key)
    {
        await using var command = this.fixture.DataSource.CreateCommand(
            """
            select o.full_version, o.state, o.published_at, o.first_seen_at
            from observations o join packages p on p.id = o.package_id
            where p.ecosystem = $1 and p.normalized_name = $2
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = key.Ecosystem });
        command.Parameters.Add(new NpgsqlParameter { Value = key.NormalizedName });
        var result = new Dictionary<string, Observation>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result[reader.GetString(0)] = new Observation(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetDateTime(2), reader.GetDateTime(3));
        }

        return result;
    }

    private sealed record Observation(string State, DateTime? PublishedAt, DateTime FirstSeenAt);
}
