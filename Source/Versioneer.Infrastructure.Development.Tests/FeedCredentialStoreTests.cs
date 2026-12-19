// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedCredentialStoreTests.cs" company="Sundews">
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
using Npgsql;
using TUnit.Core;
using Versioneer.Development.Testing;
using Versioneer.Domain.Management;
using Versioneer.Infrastructure.Accounts;
using Versioneer.Infrastructure.Feeds;

/// <summary>Stored feed credentials against PostgreSQL (ADR 0018): one per prefix, encrypted secrets only, audited without them.</summary>
[ClassDataSource<MigratedDatabaseFixture>(Shared = SharedType.PerClass)]
public sealed class FeedCredentialStoreTests
{
    private const string Actor = "test";
    private readonly MigratedDatabaseFixture fixture;

    public FeedCredentialStoreTests(MigratedDatabaseFixture fixture)
    {
        this.fixture = fixture;
    }

    private FeedCredentialStore Store => new(this.fixture.DataSource);

    [Test]
    [RequiresPostgres]
    public async Task Credential_is_added_replaced_marked_used_and_removed_with_audits()
    {
        const string prefix = "https://pkgs.example.com/store-test/";
        var store = this.Store;

        var added = await store.SetAsync(new NewFeedCredential(prefix, "basic", "ci", new byte[] { 1, 2, 3 }, "0011223344556677"), Actor, CancellationToken.None);
        var replaced = await store.SetAsync(new NewFeedCredential(prefix, "bearer", null, new byte[] { 4, 5 }, "8899aabbccddeeff"), Actor, CancellationToken.None);
        await store.MarkUsedAsync([replaced.Id], CancellationToken.None);
        await store.MarkUsedAsync([], CancellationToken.None);
        var listed = (await store.ListAsync(CancellationToken.None)).Single(x => x.Prefix == prefix);
        var removed = await store.DeleteAsync(replaced.Id, Actor, CancellationToken.None);
        var afterRemoval = await store.ListAsync(CancellationToken.None);
        var removeAgain = () => store.DeleteAsync(replaced.Id, Actor, CancellationToken.None);
        var audit = await new AuditLog(this.fixture.DataSource).ListAsync(prefix, 10, CancellationToken.None);

        added.Scheme.Should().Be("basic");
        added.Username.Should().Be("ci");
        added.LastUsedAt.Should().BeNull();
        replaced.Id.Should().Be(added.Id, "a prefix has one credential");
        replaced.Scheme.Should().Be("bearer");
        replaced.Username.Should().BeNull();
        replaced.Secret.ToArray().Should().Equal(4, 5);
        replaced.KeyId.Should().Be("8899aabbccddeeff");
        replaced.CreatedAt.Should().Be(added.CreatedAt);
        replaced.UpdatedAt.Should().BeOnOrAfter(added.UpdatedAt);
        listed.LastUsedAt.Should().NotBeNull();
        removed.Prefix.Should().Be(prefix);
        afterRemoval.Should().NotContain(x => x.Prefix == prefix);
        (await removeAgain.Should().ThrowAsync<ManagementException>()).Which.Error.Should().Be(ManagementError.FeedCredentialNotFound);
        audit.Select(x => x.Action).Should().Equal("feed-credential.removed", "feed-credential.set", "feed-credential.set");
        audit[0].Details.Should().Be("""{"scheme":"bearer"}""");
        audit[2].Details.Should().Be("""{"scheme":"basic","username":"ci"}""");
        audit.Should().AllSatisfy(x => x.Actor.Should().Be(Actor));
    }

    [Test]
    [RequiresPostgres]
    public async Task Scheme_and_username_are_checked_by_the_table()
    {
        var store = this.Store;

        var unknownScheme = () => store.SetAsync(new NewFeedCredential("https://pkgs.example.com/bad-scheme/", "digest", null, new byte[] { 1 }, "00"), Actor, CancellationToken.None);
        var basicWithoutUser = () => store.SetAsync(new NewFeedCredential("https://pkgs.example.com/no-user/", "basic", null, new byte[] { 1 }, "00"), Actor, CancellationToken.None);
        var bearerWithUser = () => store.SetAsync(new NewFeedCredential("https://pkgs.example.com/user/", "bearer", "ci", new byte[] { 1 }, "00"), Actor, CancellationToken.None);

        await unknownScheme.Should().ThrowAsync<PostgresException>();
        await basicWithoutUser.Should().ThrowAsync<PostgresException>();
        await bearerWithUser.Should().ThrowAsync<PostgresException>();
    }
}
