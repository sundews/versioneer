// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LeaseApiTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Development.Testing;

/// <summary>
/// Leases and commits through a real server (ADR 0021, ADR 0022): the lease API and its problems, allocating with a
/// lease, <c>LeaseHeld</c> with <c>Retry-After</c>, the commit checked against the OIDC token's <c>sha</c>, and the list
/// of releases.
/// </summary>
public sealed class LeaseApiTests
{
    private const string CommitA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string CommitB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string CommitC = "cccccccccccccccccccccccccccccccccccccccc";
    private ScratchDatabase? database;
    private FakeOidcIssuer? issuer;
    private ServerInstance? server;
    private string? admin;

    private ServerInstance Server => this.server!;

    private FakeOidcIssuer Issuer => this.issuer!;

    [Before(Test)]
    public async Task InitializeAsync()
    {
        if (TestDatabase.AdminConnectionString == null)
        {
            return;
        }

        this.database = await ScratchDatabase.CreateAsync();
        try
        {
            this.issuer = await FakeOidcIssuer.StartAsync();

            // A generic issuer without a runId claim, like Jenkins or Entra: its tokens have no run.
            this.server = await ServerInstance.StartAsync(
                this.database.ConnectionString,
                false,
                [
                    .. this.Issuer.ServerArguments(),
                    .. this.Issuer.ServerArguments("jenkins", "generic", 1, "/jenkins", "Audience=jenkins", $"JwksUri={this.Issuer.Url}/jwks", "ClaimMap:repository=job", "ClaimMap:ref=branch"),
                ]);
            this.admin = await this.Server.AdminTokenAsync();
            await this.Server.SendAsync(HttpMethod.Post, "/v1/accounts", new JsonObject { ["name"] = "acme", ["kind"] = "organization" }, this.admin);
            var policy = new JsonObject
            {
                ["name"] = "ci",
                ["issuer"] = "github",
                ["match"] = new JsonObject { ["repository"] = "acme/Acme.Tool" },
                ["allow"] = new JsonArray("stable", "prerelease", "bump"),
            };
            var runless = new JsonObject
            {
                ["name"] = "jenkins",
                ["issuer"] = "jenkins",
                ["match"] = new JsonObject { ["repository"] = "acme-release" },
                ["allow"] = new JsonArray("stable", "prerelease", "bump"),
            };
            var applied = await this.Server.SendAsync(
                HttpMethod.Put,
                "/v1/accounts/acme/trust-policies",
                new JsonObject { ["package"] = "nuget/Acme*", ["policies"] = new JsonArray(policy, runless) },
                this.admin);
            applied.Status.Should().Be(200, applied.Body.ToString());
        }
        catch
        {
            await this.DisposeAsync();
            throw;
        }
    }

    [After(Test)]
    public async Task DisposeAsync()
    {
        if (this.server != null)
        {
            await this.server.DisposeAsync();
            this.server = null;
        }

        if (this.issuer != null)
        {
            await this.issuer.DisposeAsync();
            this.issuer = null;
        }

        if (this.database != null)
        {
            await this.database.DisposeAsync();
            this.database = null;
        }
    }

    [Test]
    [RequiresPostgres]
    public async Task A_commit_other_than_the_oidc_sha_is_refused_and_the_sha_counts_without_one()
    {
        var withSha = await this.OidcTokenAsync("41", CommitA.ToUpperInvariant());
        var withoutSha = await this.OidcTokenAsync("42", null);
        var recordRun = await this.OidcTokenAsync("43", CommitA);

        var mismatch = await this.Server.NextAsync("nuget", "Acme.Tool", Stable("1.0").With("commit", CommitB), withSha);
        var lease = await this.TakeAsync("Acme.Tool", withSha, CommitB);
        var next = await this.Server.NextAsync("nuget", "Acme.Tool", Stable("1.0"), withSha);
        var record = await this.Server.SendAsync(HttpMethod.Post, "/v1/packages/nuget/Acme.Tool/versions:record", new JsonObject { ["version"] = "1.0.9", ["commit"] = CommitA }, recordRun);
        var fromBody = await this.Server.NextAsync("nuget", "Acme.Tool", Stable(null).With("commit", CommitC), withoutSha);
        var listed = await this.ListAsync("Acme.Tool", "stable=true&withCommit=true");

        mismatch.Status.Should().Be(400, mismatch.Body.ToString());
        mismatch.Body.GetProperty("code").GetString().Should().Be("CommitMismatch");
        lease.Body.GetProperty("code").GetString().Should().Be("CommitMismatch");
        next.Status.Should().Be(200, next.Body.ToString());
        next.Body.GetProperty("commit").GetString().Should().Be(CommitA);
        record.Body.GetProperty("commit").GetString().Should().Be(CommitA);
        fromBody.Body.GetProperty("commit").GetString().Should().Be(CommitC);
        listed.Body.GetProperty("items").EnumerateArray().Select(x => (x.GetProperty("version").GetString(), x.GetProperty("commit").GetString()))
            .Should().Equal(("1.0.10", CommitC), ("1.0.9", CommitA), ("1.0.0", CommitA));
        listed.Body.TryGetProperty("latestAllocationId", out _).Should().BeFalse("the watermark of ADR 0021 is retired");
    }

    [Test]
    [RequiresPostgres]
    public async Task Only_a_workload_identity_takes_a_lease_and_the_lease_api_answers_with_its_problems()
    {
        var first = await this.OidcTokenAsync("51", CommitA);
        var second = await this.OidcTokenAsync("52", CommitA);

        var byAdmin = await this.TakeAsync("Acme.Lease", this.admin!, null);
        var taken = await this.TakeAsync("Acme.Lease", first, CommitA);
        var waiting = await this.TakeAsync("Acme.Lease", second, null);
        var id = taken.Body.GetProperty("id").GetString();
        var waitingId = waiting.Body.GetProperty("id").GetString();
        var foreign = await this.Server.SendAsync(HttpMethod.Get, $"/v1/packages/nuget/Acme.Lease/leases/{id}", token: second);
        var notHeld = await this.Server.SendAsync(HttpMethod.Put, $"/v1/packages/nuget/Acme.Lease/leases/{waitingId}/base", new JsonObject { ["baseVersion"] = null }, second);
        var set = await this.Server.SendAsync(HttpMethod.Put, $"/v1/packages/nuget/Acme.Lease/leases/{id}/base", new JsonObject { ["baseVersion"] = null, ["baseCommit"] = null }, first);
        var conflict = await this.Server.SendAsync(HttpMethod.Put, $"/v1/packages/nuget/Acme.Lease/leases/{id}/base", new JsonObject { ["baseVersion"] = "1.0.0", ["baseCommit"] = CommitA }, first);
        var renewed = await this.Server.SendAsync(HttpMethod.Post, $"/v1/packages/nuget/Acme.Lease/leases/{id}/renew", token: first);
        var unknown = await this.Server.SendAsync(HttpMethod.Get, $"/v1/packages/nuget/Acme.Lease/leases/{Guid.NewGuid()}", token: first);
        var released = await this.Server.SendAsync(HttpMethod.Delete, $"/v1/packages/nuget/Acme.Lease/leases/{id}", token: first);
        var releasedAgain = await this.Server.SendAsync(HttpMethod.Delete, $"/v1/packages/nuget/Acme.Lease/leases/{id}", token: first);
        var ended = await this.Server.SendAsync(HttpMethod.Post, $"/v1/packages/nuget/Acme.Lease/leases/{id}/renew", token: first);
        var promoted = await this.Server.SendAsync(HttpMethod.Get, $"/v1/packages/nuget/Acme.Lease/leases/{waitingId}", token: second);

        byAdmin.Status.Should().Be(403, byAdmin.Body.ToString());
        byAdmin.Body.GetProperty("code").GetString().Should().Be("LeaseRequiresWorkload");
        taken.Status.Should().Be(200, taken.Body.ToString());
        taken.Body.GetProperty("state").GetString().Should().Be("held");
        taken.Body.GetProperty("position").GetInt32().Should().Be(0);
        waiting.Body.GetProperty("state").GetString().Should().Be("waiting");
        waiting.Body.GetProperty("position").GetInt32().Should().Be(1);
        foreign.Status.Should().Be(403);
        foreign.Body.GetProperty("code").GetString().Should().Be("LeaseOwnedByAnotherRun");
        notHeld.Status.Should().Be(409);
        notHeld.Body.GetProperty("code").GetString().Should().Be("LeaseNotHeld");
        set.Body.GetProperty("baseSet").GetBoolean().Should().BeTrue();
        conflict.Status.Should().Be(409);
        conflict.Body.GetProperty("code").GetString().Should().Be("LeaseBaseConflict");
        renewed.Status.Should().Be(200, renewed.Body.ToString());
        unknown.Status.Should().Be(404);
        unknown.Body.GetProperty("code").GetString().Should().Be("LeaseNotFound");
        released.Status.Should().Be(204);
        releasedAgain.Status.Should().Be(204);
        ended.Status.Should().Be(410);
        ended.Body.GetProperty("code").GetString().Should().Be("LeaseEnded");
        promoted.Body.GetProperty("state").GetString().Should().Be("held");
    }

    [Test]
    [RequiresPostgres]
    public async Task Allocating_with_the_lease_bumps_its_release_base_and_others_wait_with_LeaseHeld()
    {
        await this.Server.NextAsync("nuget", "Acme.Based", Stable("1.2").With("commit", CommitA), this.admin);
        await this.Server.NextAsync("nuget", "Acme.Based", Stable("2.0").With("commit", CommitB), this.admin);
        var run = await this.OidcTokenAsync("61", CommitA);
        var taken = await this.TakeAsync("Acme.Based", run, null);
        var id = taken.Body.GetProperty("id").GetString()!;
        await this.Server.SendAsync(HttpMethod.Put, $"/v1/packages/nuget/Acme.Based/leases/{id}/base", new JsonObject { ["baseVersion"] = "1.2.0", ["baseCommit"] = CommitA }, run);

        using var held = new HttpRequestMessage(HttpMethod.Post, "/v1/packages/nuget/Acme.Based/versions:next")
        {
            Content = new StringContent(Stable(null).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        held.Headers.Authorization = new AuthenticationHeaderValue("Bearer", this.admin);
        using var heldResponse = await this.Server.Client.SendAsync(held);
        var prerelease = await this.Server.NextAsync("nuget", "Acme.Based", Stable(null).With("isStable", false).With("stage", "dev").With("prereleaseFormat", "u{DateTime}-{Stage}"), this.admin);
        var lost = await this.Server.NextAsync("nuget", "Acme.Based", Stable(null).With("lease", Guid.NewGuid().ToString()), run);
        var invalid = await this.Server.NextAsync("nuget", "Acme.Based", Stable(null).With("lease", "nope"), run);
        var next = await this.Server.NextAsync("nuget", "Acme.Based", Stable(null).With("bump", "minor").With("lease", id), run);
        var lease = await this.Server.SendAsync(HttpMethod.Get, $"/v1/packages/nuget/Acme.Based/leases/{id}", token: run);
        var free = await this.Server.NextAsync("nuget", "Acme.Based", Stable(null), this.admin);

        ((int)heldResponse.StatusCode).Should().Be(409);
        heldResponse.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(5));
        (await heldResponse.Content.ReadAsStringAsync()).Should().Contain("LeaseHeld");
        prerelease.Status.Should().Be(200, prerelease.Body.ToString());
        lost.Status.Should().Be(409);
        lost.Body.GetProperty("code").GetString().Should().Be("LeaseLost");
        invalid.Status.Should().Be(400);
        next.Status.Should().Be(200, next.Body.ToString());
        next.Body.GetProperty("version").GetString().Should().Be("1.3.0");
        lease.Body.GetProperty("state").GetString().Should().Be("ended");
        lease.Body.GetProperty("endReason").GetString().Should().Be("allocated");
        lease.Body.GetProperty("allocationId").GetInt64().Should().BePositive();
        free.Body.GetProperty("version").GetString().Should().Be("2.0.1", "the lease ended with the allocation");
    }

    [Test]
    [RequiresPostgres]
    public async Task The_patch_step_is_a_package_setting_and_a_hotfix_lease_gets_the_next_patch_in_its_room()
    {
        await this.Server.NextAsync("nuget", "Acme.Hotfix", Stable("1.3").With("commit", CommitA), this.admin);
        var stepped = await this.Server.SendAsync(HttpMethod.Patch, "/v1/packages/nuget/Acme.Hotfix", new JsonObject { ["patchStep"] = 10 }, this.admin);
        var invalid = await this.Server.SendAsync(HttpMethod.Patch, "/v1/packages/nuget/Acme.Hotfix", new JsonObject { ["patchStep"] = 5 }, this.admin);
        var fourPart = await this.Server.SendAsync(HttpMethod.Patch, "/v1/packages/nuget/Acme.Hotfix", new JsonObject { ["scheme"] = "four-part", ["line"] = "2.0.0" }, this.admin);
        var ordinary = await this.Server.NextAsync("nuget", "Acme.Hotfix", Stable(null).With("commit", CommitB), this.admin);
        await this.Server.NextAsync("nuget", "Acme.Hotfix", Stable(null).With("commit", CommitC), this.admin);
        var run = await this.OidcTokenAsync("71", null);
        var taken = await this.TakeAsync("Acme.Hotfix", run, null);
        var id = taken.Body.GetProperty("id").GetString()!;
        var based = await this.Server.SendAsync(HttpMethod.Put, $"/v1/packages/nuget/Acme.Hotfix/leases/{id}/base", new JsonObject { ["baseVersion"] = "1.3.10", ["baseCommit"] = CommitB, ["hotfix"] = true }, run);
        var hotfix = await this.Server.NextAsync("nuget", "Acme.Hotfix", Stable(null).With("lease", id), run);
        var second = await this.OidcTokenAsync("72", null);
        var secondId = (await this.TakeAsync("Acme.Hotfix", second, null)).Body.GetProperty("id").GetString()!;
        await this.Server.SendAsync(HttpMethod.Put, $"/v1/packages/nuget/Acme.Hotfix/leases/{secondId}/base", new JsonObject { ["baseVersion"] = "1.3.10", ["baseCommit"] = CommitB, ["hotfix"] = true }, second);
        var taken2 = await this.Server.NextAsync("nuget", "Acme.Hotfix", Stable(null).With("lease", secondId), second);
        await this.Server.SendAsync(HttpMethod.Delete, $"/v1/packages/nuget/Acme.Hotfix/leases/{secondId}", token: second);
        await this.Server.NextAsync("nuget", "Acme.Plain", Stable("1.0").With("commit", CommitA), this.admin);
        var plain = await this.OidcTokenAsync("73", null);
        var plainId = (await this.TakeAsync("Acme.Plain", plain, null)).Body.GetProperty("id").GetString()!;
        var noRoom = await this.Server.SendAsync(HttpMethod.Put, $"/v1/packages/nuget/Acme.Plain/leases/{plainId}/base", new JsonObject { ["baseVersion"] = "1.0.0", ["baseCommit"] = CommitA, ["hotfix"] = true }, plain);
        var package = await this.Server.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Acme.Hotfix", token: this.admin);

        stepped.Status.Should().Be(200, stepped.Body.ToString());
        stepped.Body.GetProperty("patchStep").GetInt32().Should().Be(10);
        invalid.Status.Should().Be(400);
        invalid.Body.GetProperty("code").GetString().Should().Be("InvalidRequest");
        fourPart.Status.Should().Be(409);
        fourPart.Body.GetProperty("code").GetString().Should().Be("SchemeChangeRejected");
        ordinary.Body.GetProperty("version").GetString().Should().Be("1.3.10");
        taken.Body.GetProperty("patchStep").GetInt32().Should().Be(10);
        based.Status.Should().Be(200, based.Body.ToString());
        based.Body.GetProperty("hotfix").GetBoolean().Should().BeTrue();
        hotfix.Status.Should().Be(200, hotfix.Body.ToString());
        hotfix.Body.GetProperty("version").GetString().Should().Be("1.3.11");
        hotfix.Body.GetProperty("hotfix").GetBoolean().Should().BeTrue();
        taken2.Status.Should().Be(409);
        taken2.Body.GetProperty("code").GetString().Should().Be("HotfixRoomTaken");
        noRoom.Status.Should().Be(409);
        noRoom.Body.GetProperty("code").GetString().Should().Be("HotfixNotAllowed");
        package.Body.GetProperty("patchStep").GetInt32().Should().Be(10);
    }

    [Test]
    [RequiresPostgres]
    public async Task A_token_without_a_run_holds_its_lease_by_its_subject_through_allocation_and_release()
    {
        var jenkins = await this.RunlessTokenAsync();

        var taken = await this.Server.SendAsync(HttpMethod.Post, "/v1/packages/nuget/Acme.Runless/leases", new JsonObject { ["stage"] = "production", ["runId"] = "17", ["holdSeconds"] = 600 }, jenkins);
        var id = taken.Body.GetProperty("id").GetString()!;
        var polled = await this.Server.SendAsync(HttpMethod.Get, $"/v1/packages/nuget/Acme.Runless/leases/{id}", token: jenkins);
        var based = await this.Server.SendAsync(HttpMethod.Put, $"/v1/packages/nuget/Acme.Runless/leases/{id}/base", new JsonObject { ["baseVersion"] = null, ["baseCommit"] = null }, jenkins);
        var renewed = await this.Server.SendAsync(HttpMethod.Post, $"/v1/packages/nuget/Acme.Runless/leases/{id}/renew", token: jenkins);
        var next = await this.Server.NextAsync("nuget", "Acme.Runless", Stable("1.0").With("lease", id), jenkins);
        var again = await this.Server.SendAsync(HttpMethod.Post, "/v1/packages/nuget/Acme.Runless/leases", new JsonObject { ["stage"] = "production", ["runId"] = "17", ["holdSeconds"] = 600 }, jenkins);
        var againId = again.Body.GetProperty("id").GetString()!;
        var released = await this.Server.SendAsync(HttpMethod.Delete, $"/v1/packages/nuget/Acme.Runless/leases/{againId}", token: jenkins);
        var state = await this.Server.SendAsync(HttpMethod.Get, $"/v1/packages/nuget/Acme.Runless/leases/{againId}", token: this.admin);
        var free = await this.Server.NextAsync("nuget", "Acme.Runless", Stable(null), this.admin);

        taken.Status.Should().Be(200, taken.Body.ToString());
        taken.Body.GetProperty("state").GetString().Should().Be("held");
        polled.Status.Should().Be(200, polled.Body.ToString());
        based.Status.Should().Be(200, based.Body.ToString());
        renewed.Status.Should().Be(200, renewed.Body.ToString());
        next.Status.Should().Be(200, next.Body.ToString());
        next.Body.GetProperty("version").GetString().Should().Be("1.0.0");
        again.Status.Should().Be(200, again.Body.ToString());
        againId.Should().NotBe(id, "the first lease ended with its allocation");
        released.Status.Should().Be(204, released.Body.ToString());
        state.Body.GetProperty("endReason").GetString().Should().Be("released");
        free.Status.Should().Be(200, free.Body.ToString());
        free.Body.GetProperty("version").GetString().Should().Be("1.0.1", "the released lease holds nothing up");
    }

    [Test]
    [RequiresPostgres]
    public async Task Imported_tags_with_commits_are_releases_and_the_allocation_list_stays_as_it_was()
    {
        await this.Server.NextAsync("nuget", "Tagged.Tool", Stable("2.0"), this.admin);
        var import = await this.Server.SendAsync(
            HttpMethod.Post,
            "/v1/packages/nuget/Tagged.Tool/versions:import",
            new JsonObject
            {
                ["source"] = new JsonObject { ["type"] = "git" },
                ["versions"] = new JsonArray(new JsonObject { ["version"] = "1.4.2", ["commit"] = CommitC }, new JsonObject { ["version"] = "1.4.3" }),
            },
            this.admin);

        var releases = await this.ListAsync("Tagged.Tool", "stable=true&withCommit=true");
        var allocations = await this.ListAsync("Tagged.Tool", "limit=10");
        var badFilter = await this.ListAsync("Tagged.Tool", "withCommit=true&before=5");

        import.Status.Should().Be(200, import.Body.ToString());
        var release = releases.Body.GetProperty("items").EnumerateArray().Should().ContainSingle().Which;
        release.GetProperty("version").GetString().Should().Be("1.4.2");
        release.GetProperty("status").GetString().Should().Be("observed");
        release.GetProperty("seen").GetBoolean().Should().BeTrue();
        release.GetProperty("allocationId").ValueKind.Should().Be(JsonValueKind.Null);
        var allocation = allocations.Body.GetProperty("items").EnumerateArray().Should().ContainSingle().Which;
        allocation.GetProperty("version").GetString().Should().Be("2.0.0");
        allocation.GetProperty("commit").ValueKind.Should().Be(JsonValueKind.Null);
        allocation.GetProperty("seen").GetBoolean().Should().BeFalse();
        badFilter.Status.Should().Be(400);
    }

    private static JsonObject Stable(string? baseVersion) => new()
    {
        ["scheme"] = "three-part",
        ["base"] = baseVersion,
        ["stage"] = "production",
        ["isStable"] = true,
    };

    private Task<(int Status, JsonElement Body)> TakeAsync(string name, string token, string? commit) =>
        this.Server.SendAsync(HttpMethod.Post, $"/v1/packages/nuget/{name}/leases", new JsonObject { ["stage"] = "production", ["commit"] = commit, ["holdSeconds"] = 600 }, token);

    private Task<(int Status, JsonElement Body)> ListAsync(string name, string query) =>
        this.Server.SendAsync(HttpMethod.Get, $"/v1/packages/nuget/{name}/versions?{query}", token: this.admin);

    private async Task<string> RunlessTokenAsync()
    {
        var claims = new Dictionary<string, object> { ["sub"] = "job/acme-release", ["job"] = "acme-release", ["branch"] = "main", ["build"] = "17" };
        var (status, body) = await this.Server.ExchangeAsync(this.Issuer.Token(claims, "jenkins", issuer: this.Issuer.Url + "/jenkins"));
        status.Should().Be(200, body.ToString());
        return body.GetProperty("access_token").GetString()!;
    }

    private async Task<string> OidcTokenAsync(string runId, string? sha)
    {
        var claims = FakeOidcIssuer.GitHubClaims(runId: runId);
        if (sha != null)
        {
            claims["sha"] = sha;
        }

        var (status, body) = await this.Server.ExchangeAsync(this.Issuer.Token(claims, this.Server.Audience));
        status.Should().Be(200, body.ToString());
        return body.GetProperty("access_token").GetString()!;
    }
}
