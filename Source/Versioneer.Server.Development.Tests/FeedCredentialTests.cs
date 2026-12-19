// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedCredentialTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core;
using Versioneer.Development.Testing;
using Versioneer.Infrastructure.Feeds;
using Versioneer.Server.Feeds;

/// <summary>
/// Feed credentials through a real server (ADR 0018): the <c>/v1/feed-credentials</c> API, and private feeds of the fake
/// registry that answer 401 until the server sends their credential, for <c>versions:import</c> and <c>feeds:sync</c>.
/// </summary>
public sealed class FeedCredentialTests
{
    private const string Secret = "s3cret-feed-token";
    private const string OtherSecret = "an0ther-feed-token";
    private static readonly byte[] KeyA = RandomNumberGenerator.GetBytes(32);
    private static readonly byte[] KeyB = RandomNumberGenerator.GetBytes(32);

    [Test]
    [RequiresPostgres]
    public async Task Credentials_are_set_replaced_listed_and_removed_without_their_secrets()
    {
        await using var context = await FeedTestContext.StartAsync(_ => [Key(KeyA), "--Versioneer:Feeds:AllowedHosts:1=pkgs.example.com"]);

        var set = await PutAsync(context, "HTTPS://Pkgs.Example.com:443/acme", "basic", "ci", Secret);
        var replaced = await PutAsync(context, "https://pkgs.example.com/acme/", "bearer", null, OtherSecret);
        var below = await PutAsync(context, "https://pkgs.example.com/acme/feed", "token", null, Secret);
        var listed = await context.SendAsync(HttpMethod.Get, "/v1/feed-credentials");
        var removed = await context.SendAsync(HttpMethod.Delete, $"/v1/feed-credentials/{Id(below)}");
        var removedAgain = await context.SendAsync(HttpMethod.Delete, $"/v1/feed-credentials/{Id(below)}");
        var notANumber = await context.SendAsync(HttpMethod.Delete, "/v1/feed-credentials/acme");
        var afterRemoval = await context.SendAsync(HttpMethod.Get, "/v1/feed-credentials");
        var stored = await context.ScalarAsync<byte[]>("select secret from feed_credentials where id = $1", Id(set));
        var keyId = await context.ScalarAsync<string>("select key_id from feed_credentials where id = $1", Id(set));
        var audit = await AuditAsync(context);

        set.Status.Should().Be(200, set.Body.ToString());
        set.Body.GetProperty("prefix").GetString().Should().Be("https://pkgs.example.com/acme/", "the prefix is stored in its canonical form");
        set.Body.GetProperty("scheme").GetString().Should().Be("basic");
        set.Body.GetProperty("username").GetString().Should().Be("ci");
        set.Body.GetProperty("lastUsedAt").ValueKind.Should().Be(JsonValueKind.Null);
        set.Body.EnumerateObject().Select(x => x.Name).Should().BeEquivalentTo("id", "prefix", "scheme", "username", "createdAt", "updatedAt", "lastUsedAt");
        replaced.Status.Should().Be(200, replaced.Body.ToString());
        Id(replaced).Should().Be(Id(set), "a prefix has one credential, replaced in place");
        replaced.Body.GetProperty("scheme").GetString().Should().Be("bearer");
        replaced.Body.GetProperty("username").ValueKind.Should().Be(JsonValueKind.Null);
        replaced.Body.GetProperty("updatedAt").GetDateTime().Should().BeOnOrAfter(set.Body.GetProperty("updatedAt").GetDateTime());
        below.Body.GetProperty("prefix").GetString().Should().Be("https://pkgs.example.com/acme/feed/");
        listed.Status.Should().Be(200);
        listed.Body.EnumerateArray().Select(x => x.GetProperty("prefix").GetString()).Should().Equal("https://pkgs.example.com/acme/", "https://pkgs.example.com/acme/feed/");
        removed.Status.Should().Be(204);
        removedAgain.Status.Should().Be(404);
        Code(removedAgain.Body).Should().Be("FeedCredentialNotFound");
        notANumber.Status.Should().Be(404);
        Code(notANumber.Body).Should().Be("FeedCredentialNotFound");
        afterRemoval.Body.EnumerateArray().Should().ContainSingle();
        keyId.Should().Be(FeedCredentialKeys.IdOf(KeyA));
        Contains(stored, Encoding.UTF8.GetBytes(OtherSecret)).Should().BeFalse("the database holds the secret encrypted");
        audit.Select(x => (x.Action, x.Target)).Should().Equal(
            ("feed-credential.set", "https://pkgs.example.com/acme/"),
            ("feed-credential.set", "https://pkgs.example.com/acme/"),
            ("feed-credential.set", "https://pkgs.example.com/acme/feed/"),
            ("feed-credential.removed", "https://pkgs.example.com/acme/feed/"));
        audit[0].Details.Should().Contain("\"scheme\":\"basic\"").And.Contain("\"username\":\"ci\"");
        foreach (var text in new[] { set.Body, replaced.Body, below.Body, listed.Body, afterRemoval.Body }.Select(x => x.ToString()).Concat(audit.Select(x => x.Details)))
        {
            text.Should().NotContain(Secret).And.NotContain(OtherSecret);
        }
    }

    [Test]
    [RequiresPostgres]
    public async Task Invalid_credentials_and_callers_are_refused()
    {
        await using var context = await FeedTestContext.StartAsync(_ => [Key(KeyA), "--Versioneer:Feeds:AllowedHosts:1=pkgs.example.com"]);
        var deployKeyToken = await DeployKeyTokenAsync(context);

        var noUsername = await PutAsync(context, "https://pkgs.example.com/acme/", "basic", null, Secret);
        var userInfo = await PutAsync(context, $"https://ci:{Secret}@pkgs.example.com/acme/", "bearer", null, Secret);
        var query = await PutAsync(context, "https://pkgs.example.com/acme/?api-version=7", "bearer", null, Secret);
        var notAllowed = await PutAsync(context, "https://nuget.example.org/acme/", "bearer", null, Secret);
        var http = await PutAsync(context, "http://pkgs.example.com/acme/", "bearer", null, Secret);
        var badScheme = await PutAsync(context, "https://pkgs.example.com/acme/", "digest", null, Secret);
        var noSecret = await PutAsync(context, "https://pkgs.example.com/acme/", "token", null, null);
        var notAdmin = await context.Server.SendAsync(HttpMethod.Get, "/v1/feed-credentials", token: deployKeyToken);
        var notAdminPut = await context.Server.SendAsync(HttpMethod.Put, "/v1/feed-credentials", Body("https://pkgs.example.com/acme/", "bearer", null, Secret), deployKeyToken);
        var notAdminDelete = await context.Server.SendAsync(HttpMethod.Delete, "/v1/feed-credentials/1", token: deployKeyToken);
        var anonymous = await context.Server.SendAsync(HttpMethod.Get, "/v1/feed-credentials");
        var nothingStored = await context.ScalarAsync<long>("select count(*) from feed_credentials");

        foreach (var (status, body) in new[] { noUsername, userInfo, query, notAllowed, http, badScheme, noSecret })
        {
            status.Should().Be(400, body.ToString());
            Code(body).Should().Be("InvalidRequest");
            body.ToString().Should().NotContain(Secret);
        }

        Detail(noUsername.Body).Should().Contain("needs a 'username'");
        Detail(userInfo.Body).Should().Contain("user name or password");
        Detail(query.Body).Should().Contain("query or a fragment");
        Detail(notAllowed.Body).Should().Contain("isn't on the allow-list");
        Detail(http.Body).Should().Contain("only https");
        Detail(badScheme.Body).Should().Contain("basic, bearer, token");
        Detail(noSecret.Body).Should().Contain("'secret' is required");
        notAdmin.Status.Should().Be(403);
        notAdminPut.Status.Should().Be(403);
        notAdminDelete.Status.Should().Be(403);
        anonymous.Status.Should().Be(401);
        nothingStored.Should().Be(0);
    }

    [Test]
    [RequiresPostgres]
    public async Task Without_a_key_credentials_are_disabled()
    {
        await using var context = await FeedTestContext.StartAsync(_ => ["--Versioneer:Feeds:AllowedHosts:1=pkgs.example.com"]);

        var list = await context.SendAsync(HttpMethod.Get, "/v1/feed-credentials");
        var put = await PutAsync(context, "https://pkgs.example.com/acme/", "bearer", null, Secret);
        var delete = await context.SendAsync(HttpMethod.Delete, "/v1/feed-credentials/1");

        foreach (var (status, body) in new[] { list, put, delete })
        {
            status.Should().Be(400, body.ToString());
            Code(body).Should().Be("FeedCredentialsDisabled");
            Detail(body).Should().Contain("Versioneer:Feeds:CredentialKey");
        }

        context.Server.Services.GetRequiredService<FeedCredentialKeys>().IsEnabled.Should().BeFalse();
    }

    [Test]
    [RequiresPostgres]
    public async Task Import_reads_a_private_npm_feed_once_its_credential_is_set()
    {
        await using var context = await FeedTestContext.StartAsync(_ => [Key(KeyA)]);
        var registry = context.Registry;
        registry.AddNpm("private-tool", "1.0.0", "1.1.0");
        registry.RequireAuthorization("/npm/private-tool", "Bearer " + Secret);

        var before = await ImportAsync(context, "private-tool", registry.NpmUrl);
        var set = await PutAsync(context, registry.NpmUrl, "bearer", null, Secret);
        var after = await ImportAsync(context, "private-tool", registry.NpmUrl);
        var listed = await context.SendAsync(HttpMethod.Get, "/v1/feed-credentials");

        before.Status.Should().Be(502, before.Body.ToString());
        Code(before.Body).Should().Be("FeedUnavailable");
        Detail(before.Body).Should().Contain("401");
        set.Status.Should().Be(200, set.Body.ToString());
        set.Body.GetProperty("prefix").GetString().Should().Be(registry.NpmUrl + "/");
        after.Status.Should().Be(200, after.Body.ToString());
        after.Body.GetProperty("imported").GetInt32().Should().Be(2);
        listed.Body.EnumerateArray().Single().GetProperty("lastUsedAt").ValueKind.Should().Be(JsonValueKind.String, "its first use is recorded at once");
        registry.Requests.Where(x => x.Path == "/npm/private-tool").Select(x => x.Authorization).Should().Equal(new string?[] { null, "Bearer " + Secret });
    }

    [Test]
    [RequiresPostgres]
    public async Task Sync_reads_a_private_nuget_feed_once_its_credential_is_set()
    {
        await using var context = await FeedTestContext.StartAsync(_ => [Key(KeyA)]);
        var registry = context.Registry;
        registry.AddNuGet("Private.Pkg", "0.9.0", "1.0.0");
        registry.RequireAuthorization("/nuget/", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("ci:" + Secret)));
        var feeds = await context.PutFeedsAsync("nuget/Private.Pkg", new JsonObject { ["type"] = "nuget-v3", ["url"] = registry.NuGetUrl });
        await context.NextAsync("nuget/Private.Pkg", "1.0");
        await context.MakeDueAsync("check");
        await context.RunJobsAsync();

        var checkedBefore = await context.AllocationAsync("private.pkg", "1.0.0");
        var before = await context.SyncAsync("nuget/Private.Pkg");
        var set = await PutAsync(context, registry.Url + "/nuget/", "basic", "ci", Secret);
        var after = await context.SyncAsync("nuget/Private.Pkg");
        var checkedAfter = await context.AllocationAsync("private.pkg", "1.0.0");

        feeds.Status.Should().Be(200, feeds.Body.ToString());
        checkedBefore.Status.Should().Be("unknown", "the feed wants credentials");
        before.Status.Should().Be(200, before.Body.ToString());
        var beforeFeed = before.Body.GetProperty("feeds").EnumerateArray().Single();
        beforeFeed.GetProperty("found").GetBoolean().Should().BeFalse();
        beforeFeed.GetProperty("error").GetString().Should().Contain("401");
        set.Status.Should().Be(200, set.Body.ToString());
        after.Status.Should().Be(200, after.Body.ToString());
        var afterFeed = after.Body.GetProperty("feeds").EnumerateArray().Single();
        afterFeed.GetProperty("found").GetBoolean().Should().BeTrue(after.Body.ToString());
        afterFeed.GetProperty("versions").GetInt32().Should().Be(2);
        after.Body.GetProperty("seen").GetInt32().Should().Be(1);
        checkedAfter.Status.Should().Be("seen", "the feed has it, now that it can be read");
    }

    [Test]
    [RequiresPostgres]
    public async Task Credential_is_not_sent_to_another_origin_after_a_redirect()
    {
        await using var context = await FeedTestContext.StartAsync(_ => [Key(KeyA)]);
        await using var elsewhere = await FakeRegistry.StartAsync();
        var registry = context.Registry;
        elsewhere.AddNpm("moved-tool", "1.0.0");
        registry.RequireAuthorization("/npm/", "Bearer " + Secret);
        registry.Redirect("/npm/moved-tool", elsewhere.NpmUrl + "/moved-tool");
        await PutAsync(context, registry.Url, "bearer", null, Secret);

        var imported = await ImportAsync(context, "moved-tool", registry.NpmUrl);

        imported.Status.Should().Be(200, imported.Body.ToString());
        imported.Body.GetProperty("imported").GetInt32().Should().Be(1);
        registry.Requests.Should().ContainSingle(x => x.Path == "/npm/moved-tool").Which.Authorization.Should().Be("Bearer " + Secret);
        elsewhere.Requests.Should().ContainSingle(x => x.Path == "/npm/moved-tool").Which.Authorization.Should().BeNull("another port is another origin");
    }

    [Test]
    [RequiresPostgres]
    public async Task Credential_under_a_previous_key_still_decrypts_and_is_skipped_without_it()
    {
        await using var context = await FeedTestContext.StartAsync(_ => [Key(KeyA)]);
        var registry = context.Registry;
        registry.AddNpm("rotated-tool", "1.0.0");
        registry.RequireAuthorization("/npm/rotated-tool", "Bearer " + Secret);
        await PutAsync(context, registry.NpmUrl, "bearer", null, Secret);
        var newKeyOnly = await context.StartServerAsync(Key(KeyB));
        var changingKeys = await context.StartServerAsync(Key(KeyB), "--Versioneer:Feeds:PreviousCredentialKeys:0=" + Convert.ToBase64String(KeyA));

        var withoutOldKey = await ImportAsync(context, "rotated-tool", registry.NpmUrl, newKeyOnly);
        var withOldKey = await ImportAsync(context, "rotated-tool", registry.NpmUrl, changingKeys);
        var setAgain = await changingKeys.SendAsync(HttpMethod.Put, "/v1/feed-credentials", Body(registry.NpmUrl, "bearer", null, Secret), context.Admin);
        var keyId = await context.ScalarAsync<string>("select key_id from feed_credentials");
        newKeyOnly.Services.GetRequiredService<FeedCredentialCache>().Invalidate();
        var afterChange = await ImportAsync(context, "rotated-tool", registry.NpmUrl, newKeyOnly);

        withoutOldKey.Status.Should().Be(502, "a credential that can't be decrypted is skipped, so the feed answers 401");
        withOldKey.Status.Should().Be(200, withOldKey.Body.ToString());
        setAgain.Status.Should().Be(200, setAgain.Body.ToString());
        keyId.Should().Be(FeedCredentialKeys.IdOf(KeyB), "a credential set again is encrypted with the current key");
        afterChange.Status.Should().Be(200, afterChange.Body.ToString());
    }

    [Test]
    [RequiresPostgres]
    public async Task Decrypted_credentials_are_kept_for_a_minute_unless_invalidated()
    {
        await using var context = await FeedTestContext.StartAsync(_ => [Key(KeyA)]);
        var store = context.Server.Services.GetRequiredService<FeedCredentialStore>();
        var keys = context.Server.Services.GetRequiredService<FeedCredentialKeys>();
        var clock = new ManualClock();
        using var cache = new FeedCredentialCache(store, keys, NullLogger<FeedCredentialCache>.Instance, clock);
        var first = new Uri("https://first.example.com/feed/index.json");
        var second = new Uri("https://second.example.com/feed/index.json");
        await StoreAsync(store, keys, "https://first.example.com/", Secret);

        await cache.LoadAsync(CancellationToken.None);
        var firstHeader = cache.HeaderFor(first);
        await StoreAsync(store, keys, "https://second.example.com/", OtherSecret);
        await cache.LoadAsync(CancellationToken.None);
        var cachedSecond = cache.HeaderFor(second);
        clock.Advance(FeedCredentialCache.Lifetime);
        await cache.LoadAsync(CancellationToken.None);
        var expiredSecond = cache.HeaderFor(second);
        await context.ExecuteAsync("update feed_credentials set secret = set_byte(secret, 13, get_byte(secret, 13) # 1) where prefix = 'https://second.example.com/'");
        await cache.LoadAsync(CancellationToken.None);
        var cachedTampered = cache.HeaderFor(second);
        cache.Invalidate();
        await cache.LoadAsync(CancellationToken.None);
        var tampered = cache.HeaderFor(second);

        firstHeader!.ToString().Should().Be("Bearer " + Secret);
        cache.HeaderFor(new Uri("https://first.example.com:8443/feed/index.json")).Should().BeNull("another port is another origin");
        cachedSecond.Should().BeNull("the credentials in memory are less than a minute old");
        expiredSecond!.ToString().Should().Be("Bearer " + OtherSecret);
        cachedTampered.Should().NotBeNull();
        tampered.Should().BeNull("a credential that doesn't decrypt is skipped");
        cache.Loaded.Select(x => x.Prefix.AbsoluteUri).Should().Equal("https://first.example.com/");
    }

    private static string Key(byte[] key) => "--Versioneer:Feeds:CredentialKey=" + Convert.ToBase64String(key);

    private static JsonObject Body(string prefix, string scheme, string? username, string? secret) =>
        new() { ["prefix"] = prefix, ["scheme"] = scheme, ["username"] = username, ["secret"] = secret };

    private static Task<(int Status, JsonElement Body)> PutAsync(FeedTestContext context, string prefix, string scheme, string? username, string? secret) =>
        context.SendAsync(HttpMethod.Put, "/v1/feed-credentials", Body(prefix, scheme, username, secret));

    private static Task<(int Status, JsonElement Body)> ImportAsync(FeedTestContext context, string name, string url, ServerInstance? server = null) =>
        (server ?? context.Server).SendAsync(
            HttpMethod.Post,
            $"/v1/packages/semver/{name}/versions:import",
            new JsonObject { ["source"] = new JsonObject { ["type"] = "npm", ["url"] = url } },
            context.Admin);

    private static async Task StoreAsync(FeedCredentialStore store, FeedCredentialKeys keys, string prefix, string secret)
    {
        var (sealedSecret, keyId) = keys.Encrypt(prefix, secret);
        await store.SetAsync(new NewFeedCredential(prefix, "bearer", null, sealedSecret, keyId), "test", CancellationToken.None);
    }

    private static long Id((int Status, JsonElement Body) response) => response.Body.GetProperty("id").GetInt64();

    private static string? Code(JsonElement body) => body.TryGetProperty("code", out var code) ? code.GetString() : null;

    private static string? Detail(JsonElement body) => body.TryGetProperty("detail", out var detail) ? detail.GetString() : null;

    private static async Task<(string Action, string Target, string Details)[]> AuditAsync(FeedTestContext context)
    {
        await using var command = context.DataSource.CreateCommand(
            "select action, target, coalesce(details, '') from audit_events where action like 'feed-credential.%' order by id");
        await using var reader = await command.ExecuteReaderAsync();
        var events = new List<(string, string, string)>();
        while (await reader.ReadAsync())
        {
            events.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }

        return [.. events];
    }

    private static async Task<string> DeployKeyTokenAsync(FeedTestContext context)
    {
        await context.SendAsync(HttpMethod.Post, "/v1/accounts", new JsonObject { ["name"] = "acme", ["kind"] = "organization" });
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (status, body) = await context.SendAsync(
            HttpMethod.Post,
            "/v1/accounts/acme/deploy-keys",
            new JsonObject
            {
                ["name"] = "acme-ci",
                ["publicKey"] = key.ExportSubjectPublicKeyInfoPem(),
                ["patterns"] = new JsonArray("nuget/AcmeCi*"),
                ["allow"] = new JsonArray("stable"),
                ["expiresAt"] = DateTime.UtcNow.AddDays(30).ToString("O"),
            });
        status.Should().Be(201, body.ToString());
        var token = await context.Server.TokenAsync(key, body.GetProperty("id").GetString()!);
        return token.Body.GetProperty("access_token").GetString()!;
    }

    private static bool Contains(byte[] haystack, byte[] needle) =>
        Enumerable.Range(0, haystack.Length - needle.Length + 1).Any(i => haystack.AsSpan(i, needle.Length).SequenceEqual(needle));

    /// <summary>A clock that moves only when told to.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long timestamp = 1;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref this.timestamp);

        public void Advance(TimeSpan by) => Interlocked.Add(ref this.timestamp, by.Ticks);
    }
}
