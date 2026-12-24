// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ApiTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Development.Testing;

/// <summary>
/// The API through a real server: the admin key and the token endpoint (plan §7.2), the claim and audit endpoints (§9),
/// and the endpoints that are gone since the server keeps only the lease (ADR 0025).
/// </summary>
public sealed class ApiTests
{
    private ScratchDatabase? database;
    private ServerInstance? server;
    private string? admin;

    private ServerInstance Server => this.server!;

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
            this.server = await ServerInstance.StartAsync(this.database.ConnectionString);
            this.admin = await this.Server.AdminTokenAsync();
        }
        catch
        {
            // Clean up at once if start-up fails; the [After(Test)] hook then finds nothing left to dispose.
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

        if (this.database != null)
        {
            await this.database.DisposeAsync();
            this.database = null;
        }
    }

    [Test]
    [RequiresDatabase]
    public async Task The_admin_key_gets_a_token_with_the_admin_scope()
    {
        var (status, token) = await this.Server.TokenAsync(TestKeys.Admin, "admin");
        var accounts = await this.Server.SendAsync(HttpMethod.Get, "/v1/accounts", token: token.GetProperty("access_token").GetString());

        status.Should().Be(200);
        token.GetProperty("token_type").GetString().Should().Be("Bearer");
        token.GetProperty("expires_in").GetInt32().Should().Be(900);
        token.GetProperty("scope").GetString().Should().Be("admin");
        accounts.Status.Should().Be(200);
    }

    [Test]
    [RequiresDatabase]
    public async Task Bad_assertions_are_rejected()
    {
        var assertion = TestKeys.Assertion(TestKeys.Admin, "admin", this.Server.TokenUrl);
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var used = await this.Server.TokenWithAssertionAsync(assertion);
        var replay = await this.Server.TokenWithAssertionAsync(assertion);
        var wrongAudience = await this.Server.TokenAsync(TestKeys.Admin, "admin", audience: "https://elsewhere.example/v1/auth/token");
        var tooLong = await this.Server.TokenAsync(TestKeys.Admin, "admin", lifetime: TimeSpan.FromHours(1));
        var wrongKey = await this.Server.TokenAsync(stranger, "admin");
        var unknownKey = await this.Server.TokenAsync(TestKeys.Admin, "dk_unknown");
        var garbage = await this.Server.TokenWithAssertionAsync("not-a-jwt");

        used.Status.Should().Be(200);
        new[] { replay, wrongAudience, tooLong, wrongKey, unknownKey, garbage }.Should().AllSatisfy(x =>
        {
            x.Status.Should().Be(401);
            x.Body.GetProperty("error").GetString().Should().Be("invalid_client");
        });
        replay.Body.GetProperty("error_description").GetString().Should().Be("The client assertion was already used.");
        unknownKey.Body.GetProperty("error_description").GetString().Should().Be("Unknown key.");
    }

    [Test]
    [RequiresDatabase]
    public async Task Requests_need_a_valid_token()
    {
        var none = await this.Server.SendAsync(HttpMethod.Get, "/v1/accounts");
        var noLease = await this.Server.TakeLeaseAsync("nuget", "NoToken.Tool", null);
        var invalid = await this.Server.SendAsync(HttpMethod.Get, "/v1/accounts", token: "not-a-token");
        var form = await this.Server.SendAsync(HttpMethod.Post, "/v1/auth/token", new JsonObject());

        none.Status.Should().Be(401);
        none.Body.GetProperty("code").GetString().Should().Be("Unauthorized");
        noLease.Status.Should().Be(401);
        invalid.Status.Should().Be(401);
        invalid.Body.GetProperty("code").GetString().Should().Be("InvalidToken");
        form.Status.Should().Be(400);
        form.Body.GetProperty("error").GetString().Should().Be("invalid_request");
    }

    [Test]
    [RequiresDatabase]
    public async Task Anonymous_development_access_is_the_admins_but_takes_no_lease()
    {
        await using var open = await ServerInstance.StartAsync(this.database!.ConnectionString, allowAnonymous: true);

        var closed = await this.Server.SendAsync(HttpMethod.Get, "/v1/accounts");
        var accounts = await open.SendAsync(HttpMethod.Get, "/v1/accounts");
        var lease = await open.TakeLeaseAsync("nuget", "Anonymous.Tool", null);

        closed.Status.Should().Be(401);
        accounts.Status.Should().Be(200);
        lease.Status.Should().Be(403);
        lease.Body.GetProperty("code").GetString().Should().Be("LeaseRequiresWorkload");
    }

    [Test]
    [RequiresDatabase]
    public async Task OpenApi_document_describes_the_endpoints()
    {
        var (status, document) = await this.Server.SendAsync(HttpMethod.Get, "/openapi/v1.json");

        status.Should().Be(200);
        document.GetProperty("info").GetProperty("title").GetString().Should().Be("Versioneer");
        document.GetProperty("paths").EnumerateObject().Select(x => x.Name).Where(x => !x.StartsWith("/health/", StringComparison.Ordinal)).Should().BeEquivalentTo(
            [
                "/.well-known/jwks.json",
                "/v1/accounts",
                "/v1/accounts/{account}/claims",
                "/v1/accounts/{account}/trust-policies",
                "/v1/accounts/{account}/trust-policies/{name}",
                "/v1/audit",
                "/v1/auth/token",
                "/v1/info",
                "/v1/oidc/issuers",
                "/v1/packages/{ecosystem}/{name}/leases",
                "/v1/packages/{ecosystem}/{name}/leases/{id}",
                "/v1/packages/{ecosystem}/{name}/leases/{id}/renew",
            ],
            "the server keeps the lease, the accounts and their trust (ADR 0025)");
    }

    [Test]
    [RequiresDatabase]
    public async Task Removed_endpoints_are_gone()
    {
        await this.EnsureAccountAsync("acme");
        (string Method, string Path)[] removed =
        [
            ("POST", "/v1/packages/nuget/Acme.Tool"),
            ("GET", "/v1/packages/nuget/Acme.Tool"),
            ("PATCH", "/v1/packages/nuget/Acme.Tool"),
            ("POST", "/v1/packages/nuget/Acme.Tool/versions:next"),
            ("POST", "/v1/packages/nuget/Acme.Tool/versions:record"),
            ("POST", "/v1/packages/nuget/Acme.Tool/versions:import"),
            ("GET", "/v1/packages/nuget/Acme.Tool/versions"),
            ("GET", "/v1/packages/nuget/Acme.Tool/versions/latest"),
            ("GET", "/v1/packages/nuget/Acme.Tool/versions/1.0.0"),
            ("GET", "/v1/packages/nuget/Acme.Tool/line"),
            ("PUT", "/v1/packages/nuget/Acme.Tool/line"),
            ("GET", "/v1/packages/nuget/Acme.Tool/feeds"),
            ("PUT", "/v1/packages/nuget/Acme.Tool/feeds"),
            ("POST", "/v1/packages/nuget/Acme.Tool/feeds:sync"),
            ("PUT", "/v1/packages/nuget/Acme.Tool/leases/00000000-0000-7000-8000-000000000001/base"),
            ("GET", "/v1/feed-credentials"),
            ("PUT", "/v1/feed-credentials"),
            ("DELETE", "/v1/feed-credentials/1"),
            ("PATCH", "/v1/accounts/acme/claims/1"),
            ("GET", "/v1/accounts/acme/deploy-keys"),
            ("POST", "/v1/accounts/acme/deploy-keys"),
            ("DELETE", "/v1/accounts/acme/deploy-keys/dk_1"),
        ];

        foreach (var (method, path) in removed)
        {
            var (status, body) = await this.Server.SendAsync(new HttpMethod(method), path, method is "GET" or "DELETE" ? null : new JsonObject(), this.admin);

            status.Should().Be(404, $"{method} {path} is gone: {body}");
            body.TryGetProperty("code", out _).Should().BeFalse($"no endpoint answered {method} {path}");
        }
    }

    [Test]
    [RequiresDatabase]
    public async Task Jwks_publishes_the_signing_key()
    {
        var (status, jwks) = await this.Server.SendAsync(HttpMethod.Get, "/.well-known/jwks.json");

        status.Should().Be(200);
        var key = jwks.GetProperty("keys").EnumerateArray().Single();
        key.GetProperty("kty").GetString().Should().Be("EC");
        key.GetProperty("crv").GetString().Should().Be("P-256");
        key.TryGetProperty("d", out _).Should().BeFalse("only the public key is published");
    }

    [Test]
    [RequiresDatabase]
    public async Task Claims_follow_the_rules_and_protected_names_need_an_override()
    {
        await this.EnsureAccountAsync("claims-org");

        var claim = await this.ClaimAsync(new JsonObject { ["pattern"] = "nuget/ClaimsOrg*" });
        var tooShort = await this.ClaimAsync(new JsonObject { ["pattern"] = "nuget/Cla*" });
        var protectedName = await this.ClaimAsync(new JsonObject { ["pattern"] = "nuget/Microsoft.ClaimsOrg" });
        var overridden = await this.ClaimAsync(new JsonObject { ["pattern"] = "nuget/Microsoft.ClaimsOrg", ["allowProtected"] = true });
        var list = await this.Server.SendAsync(HttpMethod.Get, "/v1/accounts/claims-org/claims", token: this.admin);
        var audit = await this.Server.SendAsync(HttpMethod.Get, "/v1/audit?target=nuget/ClaimsOrg*", token: this.admin);

        claim.Status.Should().Be(201);
        claim.Body.EnumerateObject().Select(x => x.Name).Should().Equal("id", "pattern", "protectedOverride", "createdAt");
        tooShort.Status.Should().Be(400);
        tooShort.Body.GetProperty("code").GetString().Should().Be("InvalidPattern");
        protectedName.Status.Should().Be(409);
        protectedName.Body.GetProperty("code").GetString().Should().Be("ProtectedName");
        overridden.Body.GetProperty("protectedOverride").GetBoolean().Should().BeTrue();
        list.Body.GetArrayLength().Should().Be(2);
        audit.Body.EnumerateArray().Select(x => x.GetProperty("action").GetString()).Should().Equal("claim.created");
    }

    private Task<(int Status, JsonElement Body)> ClaimAsync(JsonObject body) =>
        this.Server.SendAsync(HttpMethod.Post, "/v1/accounts/claims-org/claims", body, this.admin);

    private async Task EnsureAccountAsync(string name) =>
        await this.Server.SendAsync(HttpMethod.Post, "/v1/accounts", new JsonObject { ["name"] = name, ["kind"] = "organization" }, this.admin);
}
