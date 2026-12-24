// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AccountStoreTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Management;
using Versioneer.Domain.Names;
using Versioneer.Domain.Trust;
using Versioneer.Infrastructure.Accounts;

/// <summary>Accounts, claims (plan §6.2), trust policies and assertion replay protection, on each database.</summary>
public abstract class AccountStoreTests
{
    private const string Actor = "test";
    private readonly MigratedDatabaseFixture fixture;

    protected AccountStoreTests(MigratedDatabaseFixture fixture)
    {
        this.fixture = fixture;
    }

    private AccountStore Store => new(this.fixture.Database, ProtectedNamesLoader.Parse(
        """
        entries:
          - name: Acme
            domains: [acme.example]
            patterns:
              nuget: ["Acme*"]
        """));

    [Test]
    public async Task Account_names_are_unique_ignoring_case()
    {
        await this.Store.CreateAccountAsync("Unique-One", "user", Actor, CancellationToken.None);

        var act = () => this.Store.CreateAccountAsync("unique-one", "organization", Actor, CancellationToken.None);

        (await act.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.AccountExists);
        (await this.Store.FindAccountAsync("UNIQUE-ONE", CancellationToken.None))!.Name.Should().Be("Unique-One");
    }

    [Test]
    public async Task Overlapping_claims_of_another_account_are_rejected()
    {
        var first = await this.Store.CreateAccountAsync("overlap-a", "user", Actor, CancellationToken.None);
        var second = await this.Store.CreateAccountAsync("overlap-b", "user", Actor, CancellationToken.None);
        await this.Store.AddClaimAsync(first.Id, Pattern("nuget/Overlap*"), false, Actor, CancellationToken.None);

        var exact = () => this.Store.AddClaimAsync(second.Id, Pattern("nuget/Overlap.Tool"), false, Actor, CancellationToken.None);
        var all = () => this.Store.AddClaimAsync(second.Id, Pattern("*:OverlapX*"), false, Actor, CancellationToken.None);
        var otherEcosystem = await this.Store.AddClaimAsync(second.Id, Pattern("semver/Overlap.Tool"), false, Actor, CancellationToken.None);

        (await exact.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.ClaimConflict);
        (await all.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.ClaimConflict);
        otherEcosystem.Pattern.ToString().Should().Be("semver/Overlap.Tool");
    }

    [Test]
    public async Task Claim_covered_by_an_own_claim_returns_it()
    {
        var account = await this.Store.CreateAccountAsync("covered", "user", Actor, CancellationToken.None);
        var prefix = await this.Store.AddClaimAsync(account.Id, Pattern("nuget/Covered*"), false, Actor, CancellationToken.None);

        var exact = await this.Store.AddClaimAsync(account.Id, Pattern("nuget/Covered.Tool"), false, Actor, CancellationToken.None);

        exact.Id.Should().Be(prefix.Id);
        exact.Pattern.ToString().Should().Be("nuget/Covered*");
    }

    [Test]
    public async Task Protected_names_need_an_override()
    {
        var account = await this.Store.CreateAccountAsync("protected", "organization", Actor, CancellationToken.None);

        var act = () => this.Store.AddClaimAsync(account.Id, Pattern("nuget/Acme.Tools"), false, Actor, CancellationToken.None);
        (await act.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.ProtectedName);

        var claim = await this.Store.AddClaimAsync(account.Id, Pattern("nuget/Acme.Tools"), true, Actor, CancellationToken.None);
        claim.ProtectedOverride.Should().BeTrue();
    }

    [Test]
    public async Task Concurrent_overlapping_claims_from_two_accounts_let_exactly_one_win()
    {
        var accounts = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => this.Store.CreateAccountAsync($"race-{i}", "user", Actor, CancellationToken.None)));

        var attempts = await Task.WhenAll(accounts.Select(async account =>
        {
            await using var database = this.fixture.Scratch.Open();
            try
            {
                await new AccountStore(database, ProtectedNameList.Empty)
                    .AddClaimAsync(account.Id, Pattern("nuget/Racing*"), false, Actor, CancellationToken.None);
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
    public async Task Assertion_is_accepted_once()
    {
        var expires = DateTime.UtcNow.AddMinutes(1);

        var first = await this.Store.UseAssertionAsync("admin", "jti-1", expires, CancellationToken.None);
        var replay = await this.Store.UseAssertionAsync("admin", "jti-1", expires, CancellationToken.None);
        var otherIssuer = await this.Store.UseAssertionAsync("https://ci.example", "jti-1", expires, CancellationToken.None);

        first.Should().BeTrue();
        replay.Should().BeFalse();
        otherIssuer.Should().BeTrue();
    }

    [Test]
    public async Task Audit_log_records_changes_and_is_append_only()
    {
        var account = await this.Store.CreateAccountAsync("audited", "user", Actor, CancellationToken.None);
        await this.Store.AddClaimAsync(account.Id, Pattern("nuget/Audited*"), false, "admin", CancellationToken.None);

        var events = await new AuditLog(this.fixture.Database).ListAsync("nuget/Audited*", 10, CancellationToken.None);
        var delete = () => this.fixture.ExecuteAsync("delete from audit_events");
        var update = () => this.fixture.ExecuteAsync("update audit_events set actor = 'nobody'");

        events.Should().ContainSingle().Which.Should().Match<AuditEvent>(x => x.Action == "claim.created" && x.Actor == "admin");
        await delete.Should().ThrowAsync<DbException>().WithMessage("*audit_events is append-only*");
        await update.Should().ThrowAsync<DbException>().WithMessage("*audit_events is append-only*");
    }

    [Test]
    public async Task A_very_long_token_ID_is_accepted_once_too()
    {
        var id = new string('j', 5000);

        (await this.Store.UseAssertionAsync("long", id + "1", DateTime.UtcNow.AddMinutes(1), CancellationToken.None)).Should().BeTrue();
        (await this.Store.UseAssertionAsync("long", id + "1", DateTime.UtcNow.AddMinutes(1), CancellationToken.None)).Should().BeFalse();
        (await this.Store.UseAssertionAsync("long", id + "2", DateTime.UtcNow.AddMinutes(1), CancellationToken.None)).Should().BeTrue();
    }

    [Test]
    public async Task A_token_ID_is_compared_exactly_and_used_once_however_many_ask()
    {
        var expires = DateTime.UtcNow.AddMinutes(1);

        var used = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => this.Store.UseAssertionAsync("race", "Token-é", expires, CancellationToken.None)));

        used.Count(x => x).Should().Be(1);
        (await this.Store.UseAssertionAsync("race", "token-é", expires, CancellationToken.None)).Should().BeTrue("another case is another token");
        (await this.Store.UseAssertionAsync("race", "Token-e", expires, CancellationToken.None)).Should().BeTrue("another accent is another token");
    }

    [Test]
    public async Task Expired_assertions_are_deleted_when_a_new_one_is_used()
    {
        await this.Store.UseAssertionAsync("expiry", "old", DateTime.UtcNow.AddMinutes(-6), CancellationToken.None);
        await this.Store.UseAssertionAsync("expiry", "recent", DateTime.UtcNow.AddMinutes(-4), CancellationToken.None);
        await this.Store.UseAssertionAsync("expiry", "new", DateTime.UtcNow.AddMinutes(1), CancellationToken.None);

        var left = await this.fixture.QueryAsync("select min(jti), max(jti) from used_assertions where issuer = 'expiry'", x => (x.GetString(0), x.GetString(1)));

        left.Should().Be(("new", "recent"));
    }

    [Test]
    public async Task Trust_policies_round_trip_change_and_go()
    {
        var account = await this.Store.CreateAccountAsync("trusting", "organization", Actor, CancellationToken.None);
        var pattern = Pattern("nuget/Trusting*");
        var before = DateTime.UtcNow.AddMinutes(-1);

        var created = await this.ApplyAsync(account.Id, pattern, Policy("release", ["a.yml", "b ü\"'.yml"], null, true), Policy("preview", null, null, false));
        var again = await this.ApplyAsync(account.Id, pattern, Policy("release", null, ["refs/heads/main"], true));
        var found = await this.Store.FindTrustPoliciesAsync("github", CancellationToken.None);
        await this.Store.DeleteTrustPolicyAsync(account.Id, "release", Actor, CancellationToken.None);
        var missing = () => this.Store.DeleteTrustPolicyAsync(account.Id, "release", Actor, CancellationToken.None);

        created.Select(x => x.Name).Should().Equal("preview", "release");
        created[1].Match.Workflows.Should().Equal("a.yml", "b ü\"'.yml");
        created[1].Match.Refs.Should().BeNull();
        created[1].AccountName.Should().Be("trusting");
        (created[1].AllowStable, created[1].AllowPrerelease, created[1].AllowBump).Should().Be((true, false, false));
        created[1].CreatedAt.Kind.Should().Be(DateTimeKind.Utc);
        created[1].CreatedAt.Should().BeAfter(before).And.BeBefore(DateTime.UtcNow.AddMinutes(1));
        again.Should().ContainSingle().Which.Id.Should().Be(created[1].Id, "it is updated by name, and the other policy is gone");
        again[0].Match.Refs.Should().Equal("refs/heads/main");
        again[0].UpdatedAt.Should().BeAfter(again[0].CreatedAt);
        found.Should().Contain(x => x.Id == created[1].Id);
        (await missing.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.TrustPolicyNotFound);
        (await this.Store.ListTrustPoliciesAsync(account.Id, CancellationToken.None)).Should().BeEmpty();
    }

    [Test]
    public async Task The_first_ID_of_a_path_is_pinned_and_a_policy_can_replace_it()
    {
        var first = await this.Store.CreateAccountAsync("pinning", "organization", Actor, CancellationToken.None);
        var second = await this.Store.CreateAccountAsync("pinning-too", "organization", Actor, CancellationToken.None);

        var raced = await Task.WhenAll(Enumerable.Range(1, 8).Select(x =>
            this.Store.PinOnFirstUseAsync(first.Id, "github", TrustPin.OwnerKind, "Pinned", $"{x}", Actor, CancellationToken.None)));
        await this.Store.PinOnFirstUseAsync(second.Id, "gitlab", TrustPin.OwnerKind, "pinned", "9", Actor, CancellationToken.None);
        var both = await this.Store.ListTrustPinsAsync([first.Id, second.Id], null, CancellationToken.None);
        var gitHub = await this.Store.ListTrustPinsAsync([first.Id, second.Id], "github", CancellationToken.None);
        var none = await this.Store.ListTrustPinsAsync([], null, CancellationToken.None);
        for (var time = 0; time < 2; time++)
        {
            await this.ApplyAsync(first.Id, Pattern("nuget/Pinned*"), Policy("release", null, null, true) with { Match = Match("Pinned/Tool"), OwnerId = "100", RepositoryId = "200" });
        }

        var replaced = await this.Store.ListTrustPinsAsync([first.Id], "github", CancellationToken.None);
        var events = await new AuditLog(this.fixture.Database).ListAsync("github:owner:pinned", 10, CancellationToken.None);

        raced.Distinct().Should().ContainSingle("two instances pinning at once agree on one");
        both.Select(x => (x.AccountId, x.Issuer, x.Path)).Should().Equal((first.Id, "github", "pinned"), (second.Id, "gitlab", "pinned"));
        gitHub.Should().ContainSingle().Which.Id.Should().Be(raced[0]);
        gitHub[0].PinnedAt.Kind.Should().Be(DateTimeKind.Utc);
        none.Should().BeEmpty();
        replaced.Select(x => (x.Kind, x.Path, x.Id)).Should().Equal((TrustPin.OwnerKind, "pinned", "100"), (TrustPin.RepositoryKind, "pinned/tool", "200"));
        events.Should().HaveCount(2, "the first use and the policy's change; applying the same again changes nothing");
    }

    [Test]
    public async Task Names_and_repositories_that_no_key_holds_are_refused_and_not_cut_off()
    {
        var account = await this.Store.CreateAccountAsync("lengthy", "user", Actor, CancellationToken.None);

        var longPattern = () => this.Store.AddClaimAsync(account.Id, Pattern("nuget/" + new string('l', 256) + "*"), false, Actor, CancellationToken.None);
        var longRepository = () => this.ApplyAsync(account.Id, Pattern("nuget/Lengthy*"), Policy("release", null, null, true) with { Match = Match("lengthy/" + new string('r', 300)) });

        var longId = () => this.ApplyAsync(account.Id, Pattern("nuget/Lengthy*"), Policy("release", null, null, true) with { OwnerId = new string('1', 401) });

        (await longId.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.InvalidRequest);
        (await longPattern.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.InvalidRequest);
        (await longRepository.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.InvalidRequest);
    }

    private static NewTrustPolicy Policy(string name, string[]? workflows, string[]? refs, bool stable) =>
        new(name, "github", Match("trusting/tool", workflows, refs), stable, false, false, null, null);

    private static TrustPolicyMatch Match(string repository, string[]? workflows = null, string[]? refs = null) =>
        TrustPolicyMatch.TryCreate(repository, workflows, refs, null, out var match, out var error) ? match : throw new FormatException(error);

    private static ClaimPattern Pattern(string value) =>
        ClaimPattern.TryParse(value, EcosystemRegistry.Default, out var pattern, out var error) ? pattern : throw new FormatException(error);

    private Task<IReadOnlyList<TrustPolicyRecord>> ApplyAsync(long accountId, ClaimPattern pattern, params NewTrustPolicy[] policies) =>
        this.Store.ApplyTrustPoliciesAsync(accountId, pattern, policies, false, Actor, CancellationToken.None);
}
