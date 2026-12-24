// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TrustTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Development.Testing;

/// <summary>
/// OIDC trusted publishing through a real server and a fake issuer (plan §7.1): the token exchange, trust policies,
/// ID pinning, key rotation and the trust endpoints.
/// </summary>
public sealed class TrustTests
{
    private ScratchDatabase? database;
    private FakeOidcIssuer? issuer;
    private string? jwksFile;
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
            // Three issuers share the fake's keys: GitLab's are given by URL, Jenkins' in a file the server reads.
            this.issuer = await FakeOidcIssuer.StartAsync();
            this.jwksFile = Path.GetTempFileName();
            await File.WriteAllTextAsync(this.jwksFile, this.Issuer.Jwks());
            this.server = await ServerInstance.StartAsync(
                this.database.ConnectionString,
                false,
                [
                    .. this.Issuer.ServerArguments(),
                    .. this.Issuer.ServerArguments("gitlab", "gitlab", 1, "/gitlab", "Audience=https://versioneer.test", $"JwksUri={this.Issuer.Url}/jwks"),
                    .. this.Issuer.ServerArguments("jenkins", "generic", 2, "/jenkins", "Audience=jenkins", $"JwksFile={this.jwksFile}", "ClaimMap:repository=job", "ClaimMap:ref=branch", "ClaimMap:runId=build"),
                ]);
            this.admin = await this.Server.AdminTokenAsync();
            await this.Server.SendAsync(HttpMethod.Post, "/v1/accounts", new JsonObject { ["name"] = "acme", ["kind"] = "organization" }, this.admin);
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

        if (this.jwksFile != null)
        {
            File.Delete(this.jwksFile);
            this.jwksFile = null;
        }
    }

    [Test]
    [RequiresDatabase]
    public async Task A_matching_policy_grants_what_it_allows()
    {
        await this.ApplyAsync("nuget/Acme*", Policy("release", "acme/Acme.Tool", refs: ["refs/heads/main"], allow: ["stable", "prerelease"]));

        var (status, body) = await this.Server.ExchangeAsync(this.Issuer.GitHubToken(this.Server.Audience));
        var token = body.GetProperty("access_token").GetString()!;
        var lease = await this.Server.TakeLeaseAsync("nuget", "Acme.Tool", token);
        var other = await this.Server.TakeLeaseAsync("nuget", "Other.Tool", token);
        await this.ApplyAsync("nuget/Acme*", Policy("release", "acme/Acme.Tool", allow: ["prerelease", "bump"]));
        var withoutStable = await this.Server.ExchangeAsync(this.Issuer.GitHubToken(this.Server.Audience, runId: "1002"));
        var refused = await this.Server.TakeLeaseAsync("nuget", "Acme.Tool", withoutStable.Body.GetProperty("access_token").GetString());

        status.Should().Be(200, body.ToString());
        body.GetProperty("issued_token_type").GetString().Should().Be("urn:ietf:params:oauth:token-type:access_token");
        body.GetProperty("scope").GetString().Should().Be("nuget/Acme*:stable nuget/Acme*:prerelease");
        lease.Status.Should().Be(200, lease.Body.ToString());
        other.Status.Should().Be(403);
        withoutStable.Body.GetProperty("scope").GetString().Should().Be("nuget/Acme*:prerelease nuget/Acme*:bump");
        refused.Status.Should().Be(403, "only 'stable' lets a job take a lease");
        refused.Body.GetProperty("code").GetString().Should().Be("Forbidden");
    }

    [Test]
    [RequiresDatabase]
    public async Task Refs_workflows_and_environments_restrict_a_policy()
    {
        await this.ApplyAsync(
            "nuget/Acme*",
            Policy("release", "acme/*", refs: ["refs/heads/release/*"], workflows: [".github/workflows/release.yml"], environments: ["production"], allow: ["stable", "bump"]),
            Policy("branches", "acme/*", refs: ["refs/heads/*"], allow: ["prerelease"]));

        var release = await this.Server.ExchangeAsync(this.Issuer.GitHubToken(this.Server.Audience, gitRef: "refs/heads/release/2.0", workflow: ".github/workflows/release.yml", environment: "Production"));
        var wrongWorkflow = await this.Server.ExchangeAsync(this.Issuer.GitHubToken(this.Server.Audience, gitRef: "refs/heads/release/2.0", workflow: ".github/workflows/ci.yml", environment: "production"));
        var feature = await this.Server.ExchangeAsync(this.Issuer.GitHubToken(this.Server.Audience, gitRef: "refs/heads/feature/x"));
        var tag = await this.Server.ExchangeAsync(this.Issuer.GitHubToken(this.Server.Audience, gitRef: "refs/tags/v1"));

        release.Body.GetProperty("scope").GetString().Should().Be("nuget/Acme*:stable nuget/Acme*:prerelease nuget/Acme*:bump");
        wrongWorkflow.Body.GetProperty("scope").GetString().Should().Be("nuget/Acme*:prerelease");
        feature.Body.GetProperty("scope").GetString().Should().Be("nuget/Acme*:prerelease");
        tag.Status.Should().Be(400);
        tag.Body.GetProperty("error").GetString().Should().Be("invalid_grant");
        tag.Body.GetProperty("error_description").GetString().Should().Be("No trust policy matches github repository acme/Acme.Tool, ref refs/tags/v1, workflow .github/workflows/ci.yml.");
    }

    [Test]
    [RequiresDatabase]
    public async Task A_token_is_exchanged_once_and_the_same_run_gets_its_lease_back()
    {
        await this.ApplyAsync("nuget/Acme*", Policy("ci", "acme/Acme.Tool"));
        var token = this.Issuer.GitHubToken(this.Server.Audience, runId: "42");

        var first = await this.Server.ExchangeAsync(token);
        var replay = await this.Server.ExchangeAsync(token);
        var rerun = await this.Server.ExchangeAsync(this.Issuer.GitHubToken(this.Server.Audience, runId: "42"));
        var other = await this.Server.ExchangeAsync(this.Issuer.GitHubToken(this.Server.Audience, runId: "43"));
        var a = await this.Server.TakeLeaseAsync("nuget", "Acme.Tool", first.Body.GetProperty("access_token").GetString());
        var b = await this.Server.TakeLeaseAsync("nuget", "Acme.Tool", rerun.Body.GetProperty("access_token").GetString());
        var c = await this.Server.TakeLeaseAsync("nuget", "Acme.Tool", other.Body.GetProperty("access_token").GetString());

        replay.Status.Should().Be(400);
        replay.Body.GetProperty("error_description").GetString().Should().Contain("already exchanged");
        a.Body.GetProperty("state").GetString().Should().Be("held");
        b.Body.GetProperty("id").GetString().Should().Be(a.Body.GetProperty("id").GetString());
        c.Body.GetProperty("position").GetInt32().Should().Be(1, "another run waits in line");
    }

    [Test]
    [RequiresDatabase]
    public async Task A_job_reads_its_own_account_only()
    {
        await this.ApplyAsync("nuget/Acme*", Policy("ci", "acme/Acme.Tool"));
        await this.Server.SendAsync(HttpMethod.Post, "/v1/accounts", new JsonObject { ["name"] = "someone-else", ["kind"] = "organization" }, this.admin);
        var token = (await this.Server.ExchangeAsync(this.Issuer.GitHubToken(this.Server.Audience))).Body.GetProperty("access_token").GetString();

        var own = await this.Server.SendAsync(HttpMethod.Get, "/v1/accounts/acme/claims", token: token);
        var other = await this.Server.SendAsync(HttpMethod.Get, "/v1/accounts/someone-else/claims", token: token);
        var accounts = await this.Server.SendAsync(HttpMethod.Get, "/v1/accounts", token: token);
        var audit = await this.Server.SendAsync(HttpMethod.Get, "/v1/audit", token: token);

        own.Status.Should().Be(200);
        own.Body.EnumerateArray().Select(x => x.GetProperty("pattern").GetString()).Should().Equal("nuget/Acme*");
        other.Status.Should().Be(404);
        accounts.Status.Should().Be(403);
        audit.Status.Should().Be(403);
    }

    [Test]
    [RequiresDatabase]
    public async Task Tokens_for_another_audience_or_issuer_or_expired_are_refused()
    {
        await this.ApplyAsync("nuget/Acme*", Policy("ci", "acme/Acme.Tool"));
        var claims = FakeOidcIssuer.GitHubClaims();

        var audience = await this.Server.ExchangeAsync(this.Issuer.GitHubToken("https://elsewhere.example"));
        var untrusted = await this.Server.ExchangeAsync(this.Issuer.Token(claims, this.Server.Audience, issuer: "https://token.example"));
        var expired = await this.Server.ExchangeAsync(this.Issuer.Token(claims, this.Server.Audience, lifetime: TimeSpan.FromMinutes(-5)));
        var garbage = await this.Server.ExchangeAsync("not-a-token");

        audience.Body.GetProperty("error_description").GetString().Should().Be($"The github token is invalid: its audience isn't {this.Server.Audience}. Request the token for that audience.");
        untrusted.Body.GetProperty("error_description").GetString().Should().Be("This server doesn't trust the issuer 'https://token.example'.");
        expired.Body.GetProperty("error_description").GetString().Should().Be("The github token is invalid: it has expired.");
        garbage.Body.GetProperty("error_description").GetString().Should().Be("The subject token isn't a JWT.");
        new[] { audience.Status, untrusted.Status, expired.Status, garbage.Status }.Should().AllBeEquivalentTo(400);
    }

    [Test]
    [RequiresDatabase]
    public async Task Repository_and_owner_ids_are_pinned_on_first_use()
    {
        await this.ApplyAsync("nuget/Acme*", Policy("ci", "acme/*"));

        var first = await this.Server.ExchangeAsync(this.Issuer.GitHubToken(this.Server.Audience, repositoryId: "501", ownerId: "77"));
        var recreated = await this.Server.ExchangeAsync(this.Issuer.GitHubToken(this.Server.Audience, repositoryId: "999", ownerId: "77"));
        var otherRepository = await this.Server.ExchangeAsync(this.Issuer.GitHubToken(this.Server.Audience, repository: "acme/Acme.Other", repositoryId: "502", ownerId: "77"));
        var otherOwner = await this.Server.ExchangeAsync(this.Issuer.GitHubToken(this.Server.Audience, repository: "acme/Acme.Third", repositoryId: "503", ownerId: "666"));
        var policies = await this.Server.SendAsync(HttpMethod.Get, "/v1/accounts/acme/trust-policies", token: this.admin);

        first.Status.Should().Be(200, first.Body.ToString());
        recreated.Status.Should().Be(400);
        recreated.Body.GetProperty("error_description").GetString().Should().StartWith("The repository acme/Acme.Tool has the ID 999, but the trust policy is pinned to 501");
        otherRepository.Status.Should().Be(200, otherRepository.Body.ToString());
        otherOwner.Status.Should().Be(400);
        otherOwner.Body.GetProperty("error_description").GetString().Should().StartWith("The owner acme has the ID 666, but the trust policy is pinned to 77");
        var pins = policies.Body[0].GetProperty("pins").EnumerateArray().Select(x => $"{x.GetProperty("kind").GetString()}:{x.GetProperty("path").GetString()}={x.GetProperty("id").GetString()}");
        pins.Should().BeEquivalentTo(["owner:acme=77", "repository:acme/acme.other=502", "repository:acme/acme.tool=501"]);
        policies.Body[0].GetProperty("match").GetProperty("ownerId").GetString().Should().Be("77");
    }

    [Test]
    [RequiresDatabase]
    public async Task Applying_a_policy_with_an_id_replaces_the_pin()
    {
        await this.ApplyAsync("nuget/Acme*", Policy("ci", "acme/Acme.Tool", repositoryId: "501", ownerId: "77"));
        var recreated = this.Issuer.GitHubToken(this.Server.Audience, repositoryId: "999");

        var before = await this.Server.ExchangeAsync(recreated);
        await this.ApplyAsync("nuget/Acme*", Policy("ci", "acme/Acme.Tool", repositoryId: "999", ownerId: "77"));
        var after = await this.Server.ExchangeAsync(this.Issuer.GitHubToken(this.Server.Audience, repositoryId: "999"));

        before.Status.Should().Be(400);
        after.Status.Should().Be(200, after.Body.ToString());
    }

    [Test]
    [RequiresDatabase]
    public async Task A_rotated_issuer_key_is_fetched_when_a_token_names_it()
    {
        await this.ApplyAsync("nuget/Acme*", Policy("ci", "acme/Acme.Tool"));

        var before = await this.Server.ExchangeAsync(this.Issuer.GitHubToken(this.Server.Audience, runId: "1"));
        var cached = await this.Server.ExchangeAsync(this.Issuer.GitHubToken(this.Server.Audience, runId: "2"));
        var requestsBeforeRotation = this.Issuer.JwksRequests;
        this.Issuer.RotateKey();
        var after = await this.Server.ExchangeAsync(this.Issuer.GitHubToken(this.Server.Audience, runId: "3"));

        before.Status.Should().Be(200);
        cached.Status.Should().Be(200);
        requestsBeforeRotation.Should().Be(1);
        after.Status.Should().Be(200, after.Body.ToString());
        this.Issuer.JwksRequests.Should().Be(2);
    }

    [Test]
    [RequiresDatabase]
    public async Task GitLab_and_generic_issuers_map_their_own_claims()
    {
        await this.ApplyAsync("nuget/Acme*", Policy("gitlab", "acme/tools/acme-tool", issuer: "gitlab", refs: ["refs/heads/main"], workflows: [".gitlab-ci.yml"]));
        await this.ApplyAsync("semver/acme-*", Policy("jenkins", "acme-release", issuer: "jenkins", refs: ["main"], allow: ["prerelease"]));
        var gitlab = new System.Collections.Generic.Dictionary<string, object>
        {
            ["sub"] = "project_path:acme/tools/acme-tool:ref_type:branch:ref:main",
            ["project_path"] = "acme/tools/acme-tool",
            ["project_id"] = "8001",
            ["namespace_path"] = "acme/tools",
            ["namespace_id"] = "81",
            ["ref"] = "main",
            ["ref_type"] = "branch",
            ["ci_config_ref_uri"] = "gitlab.example/acme/tools/acme-tool//.gitlab-ci.yml@refs/heads/main",
            ["pipeline_id"] = "123",
        };
        var jenkins = new System.Collections.Generic.Dictionary<string, object> { ["sub"] = "job/acme-release", ["job"] = "acme-release", ["branch"] = "main", ["build"] = "17" };

        var fromGitLab = await this.Server.ExchangeAsync(this.Issuer.Token(gitlab, "https://versioneer.test", issuer: this.Issuer.Url + "/gitlab"));
        var fromJenkins = await this.Server.ExchangeAsync(this.Issuer.Token(jenkins, "jenkins", issuer: this.Issuer.Url + "/jenkins"));
        var issuers = await this.Server.SendAsync(HttpMethod.Get, "/v1/oidc/issuers");

        fromGitLab.Status.Should().Be(200, fromGitLab.Body.ToString());
        fromGitLab.Body.GetProperty("scope").GetString().Should().Be("nuget/Acme*:stable nuget/Acme*:prerelease");
        fromJenkins.Status.Should().Be(200, fromJenkins.Body.ToString());
        fromJenkins.Body.GetProperty("scope").GetString().Should().Be("semver/acme-*:prerelease");
        issuers.Body.EnumerateArray().Select(x => $"{x.GetProperty("name").GetString()} {x.GetProperty("kind").GetString()} {x.GetProperty("audience").GetString()}")
            .Should().Equal($"github github {this.Server.Audience}", "gitlab gitlab https://versioneer.test", "jenkins generic jenkins");
    }

    [Test]
    [RequiresDatabase]
    public async Task Apply_claims_the_pattern_and_replaces_the_patterns_policies()
    {
        var first = await this.ApplyAsync("nuget/Acme*", Policy("release", "acme/Acme.Tool"), Policy("branches", "acme/*", allow: ["prerelease"]));
        var second = await this.ApplyAsync("nuget/Acme*", Policy("release", "acme/Acme.Tool", refs: ["refs/tags/*"]));
        var claims = await this.Server.SendAsync(HttpMethod.Get, "/v1/accounts/acme/claims", token: this.admin);
        var audit = await this.Server.SendAsync(HttpMethod.Get, "/v1/audit", token: this.admin);

        first.Body.EnumerateArray().Select(x => x.GetProperty("name").GetString()).Should().BeEquivalentTo(["release", "branches"]);
        second.Body.EnumerateArray().Select(x => x.GetProperty("name").GetString()).Should().Equal("release");
        second.Body[0].GetProperty("match").GetProperty("refs")[0].GetString().Should().Be("refs/tags/*");
        claims.Body.EnumerateArray().Select(x => x.GetProperty("pattern").GetString()).Should().Contain("nuget/Acme*");
        audit.Body.EnumerateArray().Select(x => x.GetProperty("action").GetString()).Should().Contain(["trust-policy.created", "trust-policy.updated", "trust-policy.deleted"]);
    }

    [Test]
    [RequiresDatabase]
    public async Task Apply_and_delete_check_their_input()
    {
        await this.ApplyAsync("nuget/Acme*", Policy("release", "acme/Acme.Tool"));
        var token = (await this.Server.ExchangeAsync(this.Issuer.GitHubToken(this.Server.Audience))).Body.GetProperty("access_token").GetString();

        var otherPattern = await this.PutAsync("nuget/AcmeOther*", Policy("release", "acme/Acme.Tool"));
        var unknownIssuer = await this.PutAsync("nuget/Acme*", Policy("x", "acme/Acme.Tool", issuer: "travis"));
        var anyRepository = await this.PutAsync("nuget/Acme*", Policy("x", "*"));
        var noAllow = await this.PutAsync("nuget/Acme*", Policy("x", "acme/Acme.Tool", allow: []));
        var idForPattern = await this.PutAsync("nuget/Acme*", Policy("x", "acme/*", repositoryId: "1"));
        var notAdmin = await this.PutAsync("nuget/Acme*", token, Policy("release", "acme/Acme.Tool"));
        var ownList = await this.Server.SendAsync(HttpMethod.Get, "/v1/accounts/acme/trust-policies", token: token);
        var deleted = await this.Server.SendAsync(HttpMethod.Delete, "/v1/accounts/acme/trust-policies/release", token: this.admin);
        var again = await this.Server.SendAsync(HttpMethod.Delete, "/v1/accounts/acme/trust-policies/release", token: this.admin);

        otherPattern.Status.Should().Be(409);
        otherPattern.Body.GetProperty("code").GetString().Should().Be("TrustPolicyExists");
        unknownIssuer.Body.GetProperty("detail").GetString().Should().Be("Policy 'x': the server has no issuer named 'travis' (use github, gitlab, jenkins).");
        anyRepository.Body.GetProperty("detail").GetString().Should().Be("Policy 'x': '*': a '*' may only follow a fixed owner, e.g. sundews/*.");
        noAllow.Status.Should().Be(400);
        idForPattern.Body.GetProperty("detail").GetString().Should().Be("Policy 'x': a repository ID needs an exact repository, not acme/*.");
        notAdmin.Status.Should().Be(403);
        ownList.Status.Should().Be(200);
        deleted.Status.Should().Be(204);
        again.Status.Should().Be(404);
    }

    [Test]
    [RequiresDatabase]
    public async Task Github_request_endpoint_tokens_work_like_any_other()
    {
        // The token vnr gets from ACTIONS_ID_TOKEN_REQUEST_URL is an ordinary OIDC token for the requested audience.
        await this.ApplyAsync("nuget/Acme*", Policy("ci", "acme/Acme.Tool"));
        this.Issuer.RequestClaims = FakeOidcIssuer.GitHubClaims();
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{this.Issuer.Url}/token?api-version=2.0&audience={Uri.EscapeDataString(this.Server.Audience)}");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", FakeOidcIssuer.RequestToken);
        using var response = await http.SendAsync(request);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        var (status, _) = await this.Server.ExchangeAsync(document.RootElement.GetProperty("value").GetString()!);

        status.Should().Be(200);
    }

    private static JsonObject Policy(
        string name,
        string repository,
        string issuer = "github",
        string[]? refs = null,
        string[]? workflows = null,
        string[]? environments = null,
        string[]? allow = null,
        string? repositoryId = null,
        string? ownerId = null) => new()
    {
        ["name"] = name,
        ["issuer"] = issuer,
        ["match"] = new JsonObject
        {
            ["repository"] = repository,
            ["repositoryId"] = repositoryId,
            ["ownerId"] = ownerId,
            ["workflows"] = Array(workflows),
            ["refs"] = Array(refs),
            ["environments"] = Array(environments),
        },
        ["allow"] = Array(allow ?? ["stable", "prerelease"]),
    };

    private static JsonArray? Array(string[]? values) => values == null ? null : new JsonArray([.. values.Select(x => (JsonNode)x)]);

    private async Task<(int Status, JsonElement Body)> ApplyAsync(string package, params JsonObject[] policies)
    {
        var result = await this.PutAsync(package, policies);
        result.Status.Should().Be(200, result.Body.ToString());
        return result;
    }

    private Task<(int Status, JsonElement Body)> PutAsync(string package, params JsonObject[] policies) => this.PutAsync(package, this.admin, policies);

    private Task<(int Status, JsonElement Body)> PutAsync(string package, string? token, params JsonObject[] policies) =>
        this.Server.SendAsync(
            HttpMethod.Put,
            "/v1/accounts/acme/trust-policies",
            new JsonObject { ["package"] = package, ["policies"] = new JsonArray([.. policies.Select(x => (JsonNode)x)]) },
            token);
}
