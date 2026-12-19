// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AccountStoreTests.cs" company="Sundews">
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
using TUnit.Core;
using Versioneer.Development.Testing;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Management;
using Versioneer.Domain.Names;
using Versioneer.Domain.Versioning;
using Versioneer.Infrastructure.Accounts;

/// <summary>Accounts, claims (plan §6.2), deploy keys and assertion replay protection against PostgreSQL.</summary>
[ClassDataSource<MigratedDatabaseFixture>(Shared = SharedType.PerClass)]
public sealed class AccountStoreTests
{
    private const string Actor = "test";
    private readonly MigratedDatabaseFixture fixture;

    public AccountStoreTests(MigratedDatabaseFixture fixture)
    {
        this.fixture = fixture;
    }

    private AccountStore Store => new(this.fixture.DataSource, ProtectedNamesLoader.Parse(
        """
        entries:
          - name: Acme
            domains: [acme.example]
            patterns:
              nuget: ["Acme*"]
        """));

    [Test]
    [RequiresPostgres]
    public async Task Account_names_are_unique_ignoring_case()
    {
        await this.Store.CreateAccountAsync("Unique-One", "user", Actor, CancellationToken.None);

        var act = () => this.Store.CreateAccountAsync("unique-one", "organization", Actor, CancellationToken.None);

        (await act.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.AccountExists);
        (await this.Store.FindAccountAsync("UNIQUE-ONE", CancellationToken.None))!.Name.Should().Be("Unique-One");
    }

    [Test]
    [RequiresPostgres]
    public async Task Overlapping_claims_of_another_account_are_rejected()
    {
        var first = await this.Store.CreateAccountAsync("overlap-a", "user", Actor, CancellationToken.None);
        var second = await this.Store.CreateAccountAsync("overlap-b", "user", Actor, CancellationToken.None);
        await this.Store.AddClaimAsync(first.Id, Pattern("nuget/Overlap*"), null, false, Actor, CancellationToken.None);

        var exact = () => this.Store.AddClaimAsync(second.Id, Pattern("nuget/Overlap.Tool"), null, false, Actor, CancellationToken.None);
        var all = () => this.Store.AddClaimAsync(second.Id, Pattern("*:OverlapX*"), null, false, Actor, CancellationToken.None);
        var otherEcosystem = await this.Store.AddClaimAsync(second.Id, Pattern("semver/Overlap.Tool"), null, false, Actor, CancellationToken.None);

        (await exact.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.ClaimConflict);
        (await all.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.ClaimConflict);
        otherEcosystem.Pattern.ToString().Should().Be("semver/Overlap.Tool");
    }

    [Test]
    [RequiresPostgres]
    public async Task Claim_covered_by_an_own_claim_returns_it()
    {
        var account = await this.Store.CreateAccountAsync("covered", "user", Actor, CancellationToken.None);
        var prefix = await this.Store.AddClaimAsync(account.Id, Pattern("nuget/Covered*"), VersioningScheme.FourPart, false, Actor, CancellationToken.None);

        var exact = await this.Store.AddClaimAsync(account.Id, Pattern("nuget/Covered.Tool"), null, false, Actor, CancellationToken.None);

        exact.Id.Should().Be(prefix.Id);
        exact.DefaultScheme.Should().Be("four-part");
    }

    [Test]
    [RequiresPostgres]
    public async Task Protected_names_need_an_override()
    {
        var account = await this.Store.CreateAccountAsync("protected", "organization", Actor, CancellationToken.None);

        var act = () => this.Store.AddClaimAsync(account.Id, Pattern("nuget/Acme.Tools"), null, false, Actor, CancellationToken.None);
        (await act.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.ProtectedName);

        var claim = await this.Store.AddClaimAsync(account.Id, Pattern("nuget/Acme.Tools"), null, true, Actor, CancellationToken.None);
        claim.ProtectedOverride.Should().BeTrue();
    }

    [Test]
    [RequiresPostgres]
    public async Task Concurrent_overlapping_claims_from_two_accounts_let_exactly_one_win()
    {
        var accounts = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => this.Store.CreateAccountAsync($"race-{i}", "user", Actor, CancellationToken.None)));

        var attempts = await Task.WhenAll(accounts.Select(async account =>
        {
            try
            {
                await new AccountStore(this.fixture.Database.CreateDataSource(), ProtectedNameList.Empty)
                    .AddClaimAsync(account.Id, Pattern("nuget/Racing*"), null, false, Actor, CancellationToken.None);
                return true;
            }
            catch (ManagementException exception) when (exception.Error == ManagementError.ClaimConflict)
            {
                return false;
            }
        }));

        attempts.Count(x => x).Should().Be(1);
    }

    [Test]
    [RequiresPostgres]
    public async Task Deploy_key_claims_its_patterns_and_can_be_revoked()
    {
        var account = await this.Store.CreateAccountAsync("keys", "organization", Actor, CancellationToken.None);
        var key = await this.Store.CreateDeployKeyAsync(
            account.Id,
            new NewDeployKey("ci", "MFkw", [Pattern("nuget/KeyPkg*"), Pattern("semver/key-tool")], true, false, ["10.0.0.0/8"], DateTime.UtcNow.AddDays(30)),
            false,
            Actor,
            CancellationToken.None);

        var claims = await this.Store.ListClaimsAsync(account.Id, CancellationToken.None);
        var duplicate = () => this.Store.CreateDeployKeyAsync(
            account.Id,
            new NewDeployKey("ci", "MFkw", [Pattern("nuget/KeyPkg*")], true, true, null, DateTime.UtcNow.AddDays(1)),
            false,
            Actor,
            CancellationToken.None);
        await this.Store.RevokeDeployKeyAsync(account.Id, key.Id, Actor, CancellationToken.None);

        key.Id.Should().StartWith("dk_");
        key.Patterns.Should().Equal("nuget/KeyPkg*", "semver/key-tool");
        key.AllowedNetworks.Should().Equal("10.0.0.0/8");
        claims.Select(x => x.Pattern.ToString()).Should().BeEquivalentTo("nuget/KeyPkg*", "semver/key-tool");
        (await duplicate.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.DeployKeyExists);
        (await this.Store.FindDeployKeyAsync(key.Id, CancellationToken.None))!.RevokedAt.Should().NotBeNull();
    }

    [Test]
    [RequiresPostgres]
    public async Task Assertion_is_accepted_once()
    {
        var expires = DateTime.UtcNow.AddMinutes(1);

        var first = await this.Store.UseAssertionAsync("dk_replay", "jti-1", expires, CancellationToken.None);
        var replay = await this.Store.UseAssertionAsync("dk_replay", "jti-1", expires, CancellationToken.None);
        var otherIssuer = await this.Store.UseAssertionAsync("dk_other", "jti-1", expires, CancellationToken.None);

        first.Should().BeTrue();
        replay.Should().BeFalse();
        otherIssuer.Should().BeTrue();
    }

    [Test]
    [RequiresPostgres]
    public async Task Audit_log_records_changes_and_is_append_only()
    {
        var account = await this.Store.CreateAccountAsync("audited", "user", Actor, CancellationToken.None);
        await this.Store.AddClaimAsync(account.Id, Pattern("nuget/Audited*"), null, false, "admin", CancellationToken.None);

        var events = await new AuditLog(this.fixture.DataSource).ListAsync("nuget/Audited*", 10, CancellationToken.None);
        await using var command = this.fixture.DataSource.CreateCommand("delete from audit_events");
        var delete = () => command.ExecuteNonQueryAsync();

        events.Should().ContainSingle().Which.Should().Match<AuditEvent>(x => x.Action == "claim.created" && x.Actor == "admin");
        await delete.Should().ThrowAsync<Npgsql.PostgresException>();
    }

    private static ClaimPattern Pattern(string value) =>
        ClaimPattern.TryParse(value, EcosystemRegistry.Default, out var pattern, out var error) ? pattern : throw new FormatException(error);
}
