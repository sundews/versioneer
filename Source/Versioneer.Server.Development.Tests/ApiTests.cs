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
/// The Phase 2 API through a real server: the admin key, deploy keys and the token endpoint (plan §7.2), what tokens
/// allow, and the package, claim and audit endpoints (§9).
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
        if (TestDatabase.AdminConnectionString == null)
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
    [RequiresPostgres]
    public async Task Deploy_key_gets_a_token_that_allows_only_its_patterns()
    {
        var (key, keyId) = await this.CreateDeployKeyAsync("acme-ci", "nuget/AcmeCi*", ["stable", "prerelease"]);

        var (status, token) = await this.Server.TokenAsync(key, keyId, runId: "run-1");
        var accessToken = token.GetProperty("access_token").GetString()!;
        var allowed = await this.Server.NextAsync("nuget", "AcmeCi.Tool", Stable("1.0"), accessToken);
        var otherName = await this.Server.NextAsync("nuget", "Other.Tool", Stable("1.0"), accessToken);
        var adminOnly = await this.Server.SendAsync(HttpMethod.Get, "/v1/accounts", token: accessToken);

        status.Should().Be(200);
        token.GetProperty("token_type").GetString().Should().Be("Bearer");
        token.GetProperty("expires_in").GetInt32().Should().Be(900);
        token.GetProperty("scope").GetString().Should().Be("nuget/AcmeCi*:stable nuget/AcmeCi*:prerelease nuget/AcmeCi*:bump");
        allowed.Status.Should().Be(200);
        otherName.Status.Should().Be(403);
        adminOnly.Status.Should().Be(403);
    }

    [Test]
    [RequiresPostgres]
    public async Task Run_identity_comes_from_the_token_so_a_rerun_gets_the_same_version()
    {
        var (key, keyId) = await this.CreateDeployKeyAsync("rerun-ci", "nuget/RerunCi*", ["stable"]);
        var first = await this.TokenFor(key, keyId, "run-9");
        var rerun = await this.TokenFor(key, keyId, "run-9");
        var other = await this.TokenFor(key, keyId, "run-10");

        var a = await this.Server.NextAsync("nuget", "RerunCi.Tool", Stable("3.1"), first);
        var b = await this.Server.NextAsync("nuget", "RerunCi.Tool", Stable("3.1"), rerun);
        var c = await this.Server.NextAsync("nuget", "RerunCi.Tool", Stable("3.1"), other);

        a.Body.GetProperty("version").GetString().Should().Be("3.1.0");
        b.Body.GetProperty("version").GetString().Should().Be("3.1.0");
        b.Body.GetProperty("reused").GetBoolean().Should().BeTrue();
        c.Body.GetProperty("version").GetString().Should().Be("3.1.1");
    }

    [Test]
    [RequiresPostgres]
    public async Task Prerelease_only_key_cannot_allocate_stable_versions()
    {
        var (key, keyId) = await this.CreateDeployKeyAsync("pre-ci", "nuget/PreCi*", ["prerelease"]);
        var token = await this.TokenFor(key, keyId);

        var stable = await this.Server.NextAsync("nuget", "PreCi.Tool", Stable("1.0"), token);
        var prerelease = await this.Server.NextAsync("nuget", "PreCi.Tool", Stable("1.0").With("isStable", false).With("stage", "dev"), token);

        stable.Status.Should().Be(403);
        prerelease.Status.Should().Be(200);
    }

    [Test]
    [RequiresPostgres]
    public async Task Bad_assertions_are_rejected()
    {
        var (key, keyId) = await this.CreateDeployKeyAsync("bad-ci", "nuget/BadCi*", ["stable"]);
        var assertion = TestKeys.Assertion(key, keyId, this.Server.TokenUrl);
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var used = await this.Server.TokenWithAssertionAsync(assertion);
        var replay = await this.Server.TokenWithAssertionAsync(assertion);
        var wrongAudience = await this.Server.TokenAsync(key, keyId, audience: "https://elsewhere.example/v1/auth/token");
        var tooLong = await this.Server.TokenAsync(key, keyId, lifetime: TimeSpan.FromHours(1));
        var wrongKey = await this.Server.TokenAsync(stranger, keyId);
        var unknownKey = await this.Server.TokenAsync(key, "dk_unknown");

        used.Status.Should().Be(200);
        new[] { replay, wrongAudience, tooLong, wrongKey, unknownKey }.Should().AllSatisfy(x =>
        {
            x.Status.Should().Be(401);
            x.Body.GetProperty("error").GetString().Should().Be("invalid_client");
        });
    }

    [Test]
    [RequiresPostgres]
    public async Task Revoked_key_gets_no_token()
    {
        var (key, keyId) = await this.CreateDeployKeyAsync("revoked-ci", "nuget/RevokedCi*", ["stable"]);

        var revoke = await this.Server.SendAsync(HttpMethod.Delete, $"/v1/accounts/acme/deploy-keys/{keyId}", token: this.admin);
        var token = await this.Server.TokenAsync(key, keyId);

        revoke.Status.Should().Be(204);
        token.Status.Should().Be(401);
    }

    [Test]
    [RequiresPostgres]
    public async Task Requests_need_a_valid_token()
    {
        var none = await this.Server.NextAsync("nuget", "NoToken.Tool", Stable("1.0"));
        var invalid = await this.Server.NextAsync("nuget", "NoToken.Tool", Stable("1.0"), "not-a-token");
        var form = await this.Server.SendAsync(HttpMethod.Post, "/v1/auth/token", new JsonObject());

        none.Status.Should().Be(401);
        invalid.Status.Should().Be(401);
        invalid.Body.GetProperty("code").GetString().Should().Be("InvalidToken");
        form.Status.Should().Be(400);
        form.Body.GetProperty("error").GetString().Should().Be("invalid_request");
    }

    [Test]
    [RequiresPostgres]
    public async Task OpenApi_document_describes_the_endpoints()
    {
        var (status, document) = await this.Server.SendAsync(HttpMethod.Get, "/openapi/v1.json");

        status.Should().Be(200);
        document.GetProperty("info").GetProperty("title").GetString().Should().Be("Versioneer");
        var paths = document.GetProperty("paths").EnumerateObject().Select(x => x.Name).ToList();
        paths.Should().Contain(["/v1/packages/{ecosystem}/{name}/versions:next", "/v1/auth/token", "/v1/accounts/{account}/deploy-keys"]);
    }

    [Test]
    [RequiresPostgres]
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
    [RequiresPostgres]
    public async Task Claims_follow_the_rules_and_protected_names_need_an_override()
    {
        await this.EnsureAccountAsync("claims-org");

        var claim = await this.Server.SendAsync(HttpMethod.Post, "/v1/accounts/claims-org/claims", new JsonObject { ["pattern"] = "nuget/ClaimsOrg*", ["defaultScheme"] = "four-part" }, this.admin);
        var tooShort = await this.Server.SendAsync(HttpMethod.Post, "/v1/accounts/claims-org/claims", new JsonObject { ["pattern"] = "nuget/Cla*" }, this.admin);
        var protectedName = await this.Server.SendAsync(HttpMethod.Post, "/v1/accounts/claims-org/claims", new JsonObject { ["pattern"] = "nuget/Microsoft.ClaimsOrg" }, this.admin);
        var overridden = await this.Server.SendAsync(HttpMethod.Post, "/v1/accounts/claims-org/claims", new JsonObject { ["pattern"] = "nuget/Microsoft.ClaimsOrg", ["allowProtected"] = true }, this.admin);
        var list = await this.Server.SendAsync(HttpMethod.Get, "/v1/accounts/claims-org/claims", token: this.admin);

        claim.Status.Should().Be(201);
        claim.Body.GetProperty("defaultScheme").GetString().Should().Be("four-part");
        tooShort.Status.Should().Be(400);
        tooShort.Body.GetProperty("code").GetString().Should().Be("InvalidPattern");
        protectedName.Status.Should().Be(409);
        protectedName.Body.GetProperty("code").GetString().Should().Be("ProtectedName");
        overridden.Body.GetProperty("protectedOverride").GetBoolean().Should().BeTrue();
        list.Body.GetArrayLength().Should().Be(2);
    }

    [Test]
    [RequiresPostgres]
    public async Task Package_reports_its_scheme_and_reads_are_public_unless_private()
    {
        var created = await this.Server.SendAsync(HttpMethod.Post, "/v1/packages/nuget/Public.Calendar", new JsonObject { ["scheme"] = "calendar:YYYY.MM.N" }, this.admin);
        await this.Server.SendAsync(HttpMethod.Post, "/v1/packages/nuget/Hidden.Pkg", new JsonObject { ["scheme"] = "three-part", ["isPrivate"] = true }, this.admin);
        var next = await this.Server.NextAsync("nuget", "Public.Calendar", new JsonObject { ["stage"] = "production", ["isStable"] = true }, this.admin);
        var bump = await this.Server.NextAsync("nuget", "Public.Calendar", new JsonObject { ["bump"] = "major", ["isStable"] = true }, this.admin);

        var anonymous = await this.Server.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Public.Calendar");
        var latest = await this.Server.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Public.Calendar/versions/latest");
        var hidden = await this.Server.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Hidden.Pkg");
        var hiddenForAdmin = await this.Server.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Hidden.Pkg", token: this.admin);

        created.Status.Should().Be(201);
        next.Body.GetProperty("version").GetString().Should().StartWith($"{DateTime.UtcNow.Year}.");
        bump.Status.Should().Be(409);
        bump.Body.GetProperty("code").GetString().Should().Be("OperationNotSupportedForScheme");
        anonymous.Status.Should().Be(200);
        anonymous.Body.GetProperty("scheme").GetString().Should().Be("calendar:YYYY.MM.N");
        anonymous.Body.GetProperty("bumps").GetArrayLength().Should().Be(0);
        anonymous.Body.GetProperty("manualLine").GetBoolean().Should().BeFalse();
        latest.Body.GetProperty("version").GetString().Should().Be(next.Body.GetProperty("version").GetString());
        hidden.Status.Should().Be(404);
        hiddenForAdmin.Status.Should().Be(200);
    }

    [Test]
    [RequiresPostgres]
    public async Task Record_import_line_and_scheme_change_work_through_the_api()
    {
        var first = await this.Server.NextAsync("nuget", "Managed.Pkg", Stable("1.2"), this.admin);
        var recorded = await this.Server.SendAsync(HttpMethod.Post, "/v1/packages/nuget/Managed.Pkg/versions:record", new JsonObject { ["version"] = "1.2.7" }, this.admin);
        var import = await this.Server.SendAsync(
            HttpMethod.Post,
            "/v1/packages/nuget/Managed.Pkg/versions:import",
            new JsonObject
            {
                ["source"] = new JsonObject { ["type"] = "nuget-v3", ["url"] = "https://api.nuget.org/v3/index.json" },
                ["versions"] = new JsonArray(new JsonObject { ["version"] = "1.2.9" }, new JsonObject { ["version"] = "1.2.8", ["state"] = "unlisted" }),
            },
            this.admin);
        var next = await this.Server.NextAsync("nuget", "Managed.Pkg", Stable(null), this.admin);
        var line = await this.Server.SendAsync(HttpMethod.Put, "/v1/packages/nuget/Managed.Pkg/line", new JsonObject { ["line"] = "2.0" }, this.admin);
        var patch = await this.Server.SendAsync(HttpMethod.Patch, "/v1/packages/nuget/Managed.Pkg", new JsonObject { ["scheme"] = "four-part", ["line"] = "3.0.0" }, this.admin);
        var afterPatch = await this.Server.NextAsync("nuget", "Managed.Pkg", Stable(null).With("scheme", "four-part"), this.admin);
        var lookup = await this.Server.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Managed.Pkg/versions/1.2.8");
        var history = await this.Server.SendAsync(HttpMethod.Get, "/v1/packages/nuget/Managed.Pkg/versions?limit=2");
        var audit = await this.Server.SendAsync(HttpMethod.Get, "/v1/audit?target=nuget/Managed.Pkg", token: this.admin);

        first.Body.GetProperty("version").GetString().Should().Be("1.2.0");
        recorded.Body.GetProperty("allocated").GetBoolean().Should().BeTrue();
        import.Body.GetProperty("imported").GetInt32().Should().Be(2);
        next.Body.GetProperty("version").GetString().Should().Be("1.2.10");
        line.Body.GetProperty("line").GetString().Should().Be("2.0");
        patch.Body.GetProperty("scheme").GetString().Should().Be("four-part");
        afterPatch.Body.GetProperty("version").GetString().Should().Be("3.0.0");
        lookup.Body.GetProperty("status").GetString().Should().Be("observed");
        history.Body.GetProperty("items").GetArrayLength().Should().Be(2);
        history.Body.GetProperty("next").ValueKind.Should().Be(JsonValueKind.Number);
        audit.Body.EnumerateArray().Select(x => x.GetProperty("action").GetString()).Should().Contain(["package.imported", "package.line-set", "package.scheme-changed"]);
    }

    [Test]
    [RequiresPostgres]
    public async Task Deploy_key_reads_its_own_account_only()
    {
        var (key, keyId) = await this.CreateDeployKeyAsync("reader-ci", "nuget/ReaderCi*", ["stable"]);
        await this.EnsureAccountAsync("someone-else");
        var token = await this.TokenFor(key, keyId);

        var own = await this.Server.SendAsync(HttpMethod.Get, "/v1/accounts/acme/deploy-keys", token: token);
        var other = await this.Server.SendAsync(HttpMethod.Get, "/v1/accounts/someone-else/claims", token: token);

        own.Status.Should().Be(200);
        own.Body.EnumerateArray().Should().Contain(x => x.GetProperty("id").GetString() == keyId);
        other.Status.Should().Be(404);
    }

    private static JsonObject Stable(string? baseVersion) => new()
    {
        ["scheme"] = "three-part",
        ["base"] = baseVersion,
        ["stage"] = "production",
        ["isStable"] = true,
    };

    private async Task EnsureAccountAsync(string name) =>
        await this.Server.SendAsync(HttpMethod.Post, "/v1/accounts", new JsonObject { ["name"] = name, ["kind"] = "organization" }, this.admin);

    private async Task<(ECDsa Key, string KeyId)> CreateDeployKeyAsync(string name, string pattern, string[] allow)
    {
        await this.EnsureAccountAsync("acme");
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (status, body) = await this.Server.SendAsync(
            HttpMethod.Post,
            "/v1/accounts/acme/deploy-keys",
            new JsonObject
            {
                ["name"] = name,
                ["publicKey"] = key.ExportSubjectPublicKeyInfoPem(),
                ["patterns"] = new JsonArray(pattern),
                ["allow"] = new JsonArray([.. allow.Select(x => (JsonNode)x)]),
                ["expiresAt"] = DateTime.UtcNow.AddDays(30).ToString("O"),
            },
            this.admin);
        status.Should().Be(201, body.ToString());
        return (key, body.GetProperty("id").GetString()!);
    }

    private async Task<string> TokenFor(ECDsa key, string keyId, string? runId = null) =>
        (await this.Server.TokenAsync(key, keyId, runId)).Body.GetProperty("access_token").GetString()!;
}

/// <summary>Small helpers for building request bodies.</summary>
internal static class JsonObjectExtensions
{
    public static JsonObject With(this JsonObject body, string name, JsonNode? value)
    {
        body[name] = value;
        return body;
    }
}
