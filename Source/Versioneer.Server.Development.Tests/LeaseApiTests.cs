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
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Development.Testing;

/// <summary>
/// Leases through a real server (ADR 0022): the lease API and its problems, the commit checked against the OIDC token's
/// <c>sha</c>, and tokens without a run.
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
        if (!TestDatabase.IsConfigured())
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
    [RequiresDatabase]
    public async Task A_commit_other_than_the_oidc_sha_is_refused_and_the_sha_counts_without_one()
    {
        var withSha = await this.OidcTokenAsync("41", CommitA.ToUpperInvariant());
        var withoutSha = await this.OidcTokenAsync("42", null);

        var mismatch = await this.Server.TakeLeaseAsync("nuget", "Acme.Tool", withSha, CommitB);
        var fromToken = await this.Server.TakeLeaseAsync("nuget", "Acme.Tool", withSha);
        var fromBody = await this.Server.TakeLeaseAsync("nuget", "Acme.Tool", withoutSha, CommitC.ToUpperInvariant());

        mismatch.Status.Should().Be(400, mismatch.Body.ToString());
        mismatch.Body.GetProperty("code").GetString().Should().Be("CommitMismatch");
        fromToken.Status.Should().Be(200, fromToken.Body.ToString());
        fromBody.Status.Should().Be(200, fromBody.Body.ToString());
        (await this.CommitOfAsync(fromToken.Body)).Should().Be(CommitA);
        (await this.CommitOfAsync(fromBody.Body)).Should().Be(CommitC);
    }

    [Test]
    [RequiresDatabase]
    public async Task Only_a_workload_identity_takes_a_lease_and_the_lease_api_answers_with_its_problems()
    {
        var first = await this.OidcTokenAsync("51", CommitA);
        var second = await this.OidcTokenAsync("52", CommitA);

        var byAdmin = await this.Server.TakeLeaseAsync("nuget", "Acme.Lease", this.admin);
        var taken = await this.Server.TakeLeaseAsync("nuget", "Acme.Lease", first, CommitA);
        var waiting = await this.Server.TakeLeaseAsync("nuget", "Acme.Lease", second);
        var id = taken.Body.GetProperty("id").GetString();
        var waitingId = waiting.Body.GetProperty("id").GetString();
        var foreign = await this.Server.SendAsync(HttpMethod.Get, $"/v1/packages/nuget/Acme.Lease/leases/{id}", token: second);
        var renewed = await this.Server.SendAsync(HttpMethod.Post, $"/v1/packages/nuget/Acme.Lease/leases/{id}/renew", token: first);
        var unknown = await this.Server.SendAsync(HttpMethod.Get, $"/v1/packages/nuget/Acme.Lease/leases/{Guid.NewGuid()}", token: first);
        var released = await this.Server.SendAsync(HttpMethod.Delete, $"/v1/packages/nuget/Acme.Lease/leases/{id}", token: first);
        var releasedAgain = await this.Server.SendAsync(HttpMethod.Delete, $"/v1/packages/nuget/Acme.Lease/leases/{id}", token: first);
        var ended = await this.Server.SendAsync(HttpMethod.Post, $"/v1/packages/nuget/Acme.Lease/leases/{id}/renew", token: first);
        var promoted = await this.Server.SendAsync(HttpMethod.Get, $"/v1/packages/nuget/Acme.Lease/leases/{waitingId}", token: second);

        byAdmin.Status.Should().Be(403, byAdmin.Body.ToString());
        byAdmin.Body.GetProperty("code").GetString().Should().Be("LeaseRequiresWorkload");
        taken.Status.Should().Be(200, taken.Body.ToString());
        taken.Body.EnumerateObject().Select(x => x.Name).Should().Equal("id", "state", "position", "fence", "expiresAt", "holdUntil", "endReason");
        taken.Body.GetProperty("state").GetString().Should().Be("held");
        taken.Body.GetProperty("position").GetInt32().Should().Be(0);
        waiting.Body.GetProperty("state").GetString().Should().Be("waiting");
        waiting.Body.GetProperty("position").GetInt32().Should().Be(1);
        foreign.Status.Should().Be(403);
        foreign.Body.GetProperty("code").GetString().Should().Be("LeaseOwnedByAnotherRun");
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
    [RequiresDatabase]
    public async Task A_token_without_a_run_holds_its_lease_by_its_subject_through_renewal_and_release()
    {
        var jenkins = await this.RunlessTokenAsync();
        var body = new JsonObject { ["stage"] = "production", ["runId"] = "17", ["holdSeconds"] = 600 };

        var taken = await this.Server.SendAsync(HttpMethod.Post, "/v1/packages/nuget/Acme.Runless/leases", body, jenkins);
        var id = taken.Body.GetProperty("id").GetString()!;
        var polled = await this.Server.SendAsync(HttpMethod.Get, $"/v1/packages/nuget/Acme.Runless/leases/{id}", token: jenkins);
        var renewed = await this.Server.SendAsync(HttpMethod.Post, $"/v1/packages/nuget/Acme.Runless/leases/{id}/renew", token: jenkins);
        var released = await this.Server.SendAsync(HttpMethod.Delete, $"/v1/packages/nuget/Acme.Runless/leases/{id}", token: jenkins);
        var state = await this.Server.SendAsync(HttpMethod.Get, $"/v1/packages/nuget/Acme.Runless/leases/{id}", token: this.admin);
        var again = await this.Server.SendAsync(HttpMethod.Post, "/v1/packages/nuget/Acme.Runless/leases", body, jenkins);

        taken.Status.Should().Be(200, taken.Body.ToString());
        taken.Body.GetProperty("state").GetString().Should().Be("held");
        polled.Status.Should().Be(200, polled.Body.ToString());
        renewed.Status.Should().Be(200, renewed.Body.ToString());
        released.Status.Should().Be(204, released.Body.ToString());
        state.Body.GetProperty("endReason").GetString().Should().Be("released");
        again.Status.Should().Be(200, again.Body.ToString());
        again.Body.GetProperty("id").GetString().Should().NotBe(id, "the first lease was released");
        again.Body.GetProperty("state").GetString().Should().Be("held");
    }

    [Test]
    [RequiresDatabase]
    public async Task The_admin_releases_a_jobs_lease_and_the_first_lease_is_in_the_audit_log()
    {
        var token = await this.OidcTokenAsync("61", CommitA);
        var taken = await this.Server.TakeLeaseAsync("nuget", "Acme.Stuck", token);
        var path = $"/v1/packages/nuget/Acme.Stuck/leases/{taken.Body.GetProperty("id").GetString()}";

        var released = await this.Server.SendAsync(HttpMethod.Delete, path, token: this.admin);
        var ended = await this.Server.SendAsync(HttpMethod.Get, path, token: token);
        var again = await this.Server.TakeLeaseAsync("nuget", "Acme.Stuck", token);
        var audit = await this.Server.SendAsync(HttpMethod.Get, "/v1/audit?target=nuget/Acme.Stuck", token: this.admin);

        released.Status.Should().Be(204);
        ended.Body.GetProperty("endReason").GetString().Should().Be("released");
        again.Body.GetProperty("fence").GetInt64().Should().Be(taken.Body.GetProperty("fence").GetInt64() + 1);
        var created = audit.Body.EnumerateArray().Should().ContainSingle().Which;
        created.GetProperty("action").GetString().Should().Be("package.created");
        created.GetProperty("actor").GetString().Should().Be("oidc:github:acme/Acme.Tool");
    }

    private async Task<string?> CommitOfAsync(JsonElement lease)
    {
        await using var database = this.database!.Open();
        await using var command = database.DataSource.CreateCommand($"select commit_sha from leases where id = '{lease.GetProperty("id").GetGuid()}'");
        return await command.ExecuteScalarAsync() as string;
    }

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
