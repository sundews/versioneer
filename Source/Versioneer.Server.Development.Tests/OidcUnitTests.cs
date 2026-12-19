// --------------------------------------------------------------------------------------------------------------------
// <copyright file="OidcUnitTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Collections.Generic;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using TUnit.Core;
using Versioneer.Domain.Trust;
using Versioneer.Server.Auth.Oidc;

/// <summary>OIDC issuer settings and claim mappings (plan §7.1), without a server.</summary>
public sealed class OidcUnitTests
{
    [Test]
    public void Issuers_are_read_from_configuration()
    {
        var settings = Settings(new()
        {
            ["Versioneer:Oidc:Audience"] = "https://versioneer.example",
            ["Versioneer:Oidc:Issuers:0:Name"] = "github",
            ["Versioneer:Oidc:Issuers:0:Issuer"] = "https://token.actions.githubusercontent.com/",
            ["Versioneer:Oidc:Issuers:0:Kind"] = "GitHub",
            ["Versioneer:Oidc:Issuers:1:Name"] = "jenkins",
            ["Versioneer:Oidc:Issuers:1:Issuer"] = "https://jenkins.example/oidc",
            ["Versioneer:Oidc:Issuers:1:Kind"] = "generic",
            ["Versioneer:Oidc:Issuers:1:ClaimMap:Repository"] = "repo",
            ["Versioneer:Oidc:Issuers:1:ClaimMap:runId"] = "build_tag",
        });

        settings.Audience.Should().Be("https://versioneer.example");
        settings.Find("https://token.actions.githubusercontent.com")!.Kind.Should().Be(OidcKind.GitHub);
        settings.Find("https://token.actions.githubusercontent.com/")!.Name.Should().Be("github");
        settings.Named("jenkins")!.ClaimMap.Should().BeEquivalentTo(new Dictionary<string, string> { ["repository"] = "repo", ["runId"] = "build_tag" });
        settings.Find("https://other.example").Should().BeNull();
    }

    [Test]
    [Arguments("Name", "GitHub", "Versioneer:Oidc:Issuers:0:Name must be lower-case letters, digits and hyphens, e.g. github.")]
    [Arguments("Issuer", "http://token.example", "Versioneer:Oidc:Issuers:0:Issuer must be an https URL (http only on a loopback address), e.g. https://token.actions.githubusercontent.com.")]
    [Arguments("Kind", "travis", "Versioneer:Oidc:Issuers:0:Kind must be github, gitlab, entra or generic.")]
    [Arguments("ClaimMap:branch", "ref", "Versioneer:Oidc:Issuers:0:ClaimMap:branch isn't a field. Use repository, repositoryId, owner, ownerId, ref, workflow, environment, runId, commit.")]
    [Arguments("JwksUri", "ftp://keys.example", "Versioneer:Oidc:Issuers:0:JwksUri must be an https URL (http only on a loopback address).")]
    public void Misconfigured_issuers_fail_at_start_up(string key, string value, string expected)
    {
        var values = new Dictionary<string, string?>
        {
            ["Versioneer:Oidc:Issuers:0:Name"] = "github",
            ["Versioneer:Oidc:Issuers:0:Issuer"] = "https://token.actions.githubusercontent.com",
            ["Versioneer:Oidc:Issuers:0:Kind"] = "github",
        };
        values["Versioneer:Oidc:Issuers:0:" + key] = value;

        var action = () => Settings(values);

        action.Should().Throw<InvalidOperationException>().WithMessage(expected);
    }

    [Test]
    public void An_issuer_with_only_empty_settings_is_turned_off()
    {
        var settings = Settings(new()
        {
            ["Versioneer:Oidc:Issuers:0:Name"] = string.Empty,
            ["Versioneer:Oidc:Issuers:0:Issuer"] = string.Empty,
            ["Versioneer:Oidc:Issuers:0:Kind"] = " ",
        });

        settings.Issuers.Should().BeEmpty();
        var scalar = () => Settings(new() { ["Versioneer:Oidc:Issuers:0"] = "github" });
        scalar.Should().Throw<InvalidOperationException>().WithMessage("*Name must be lower-case*");
    }

    [Test]
    public void Generic_issuers_need_a_repository_claim_and_issuers_are_unique()
    {
        var generic = () => Settings(new() { ["Versioneer:Oidc:Issuers:0:Name"] = "j", ["Versioneer:Oidc:Issuers:0:Issuer"] = "https://j.example", ["Versioneer:Oidc:Issuers:0:Kind"] = "generic" });
        var twice = () => Settings(new()
        {
            ["Versioneer:Oidc:Issuers:0:Name"] = "a",
            ["Versioneer:Oidc:Issuers:0:Issuer"] = "https://j.example",
            ["Versioneer:Oidc:Issuers:0:Kind"] = "github",
            ["Versioneer:Oidc:Issuers:1:Name"] = "b",
            ["Versioneer:Oidc:Issuers:1:Issuer"] = "https://j.example/",
            ["Versioneer:Oidc:Issuers:1:Kind"] = "gitlab",
        });

        generic.Should().Throw<InvalidOperationException>().WithMessage("*needs ClaimMap:repository*");
        twice.Should().Throw<InvalidOperationException>().WithMessage("*is configured twice*");
    }

    [Test]
    public void GitHub_claims_map_onto_the_identity()
    {
        var issuer = new OidcIssuer("github", "https://token.actions.githubusercontent.com", OidcKind.GitHub, null, null, null, new Dictionary<string, string>());
        var token = Token(FakeOidcIssuer.GitHubClaims("sundews/Sundew.Packaging", "refs/tags/release", "77", "501", "9", ".github/workflows/dotnet.yml", "release"));

        ClaimMappings.TryMap(issuer, token, out var identity, out var error).Should().BeTrue(error);

        identity.Should().Be(new WorkloadIdentity(
            "github",
            "repo:sundews/Sundew.Packaging:ref:refs/tags/release",
            "sundews/Sundew.Packaging",
            "501",
            "sundews",
            "9",
            "refs/tags/release",
            ".github/workflows/dotnet.yml",
            "release",
            "77"));
    }

    [Test]
    public void GitHub_and_GitLab_map_the_commit_from_sha()
    {
        var gitHub = new OidcIssuer("github", "https://token.actions.githubusercontent.com", OidcKind.GitHub, null, null, null, new Dictionary<string, string>());
        var gitLab = new OidcIssuer("gitlab", "https://gitlab.example", OidcKind.GitLab, null, null, null, new Dictionary<string, string>());
        var generic = new OidcIssuer("jenkins", "https://jenkins.example", OidcKind.Generic, null, null, null, new Dictionary<string, string> { ["repository"] = "job", ["commit"] = "git_commit" });
        var gitHubClaims = FakeOidcIssuer.GitHubClaims();
        gitHubClaims["sha"] = "abc";

        ClaimMappings.TryMap(gitHub, Token(gitHubClaims), out var fromGitHub, out _).Should().BeTrue();
        ClaimMappings.TryMap(gitLab, Token(new Dictionary<string, object> { ["sub"] = "s", ["project_path"] = "group/project", ["sha"] = "def" }), out var fromGitLab, out _).Should().BeTrue();
        ClaimMappings.TryMap(generic, Token(new Dictionary<string, object> { ["sub"] = "s", ["job"] = "build", ["git_commit"] = "123" }), out var fromGeneric, out _).Should().BeTrue();

        fromGitHub!.Commit.Should().Be("abc");
        fromGitLab!.Commit.Should().Be("def");
        fromGeneric!.Commit.Should().Be("123");
    }

    [Test]
    public void Entra_maps_the_application_and_tenant_and_claim_maps_override()
    {
        var entra = new OidcIssuer("entra", "https://login.microsoftonline.com/t/v2.0", OidcKind.Entra, null, null, null, new Dictionary<string, string>());
        var mapped = new OidcIssuer("gitlab", "https://gitlab.example", OidcKind.GitLab, null, null, null, new Dictionary<string, string> { ["environment"] = "env_name" });
        var token = Token(new Dictionary<string, object> { ["sub"] = "s", ["oid"] = "object-1", ["azp"] = "app-1", ["tid"] = "tenant-1" });
        var gitLab = Token(new Dictionary<string, object> { ["sub"] = "s", ["project_path"] = "group/sub/project", ["ref"] = "v1", ["ref_type"] = "tag", ["env_name"] = "prod" });
        var empty = Token(new Dictionary<string, object> { ["sub"] = "s" });

        ClaimMappings.TryMap(entra, token, out var identity, out _).Should().BeTrue();
        ClaimMappings.TryMap(mapped, gitLab, out var fromGitLab, out _).Should().BeTrue();
        ClaimMappings.TryMap(mapped, empty, out _, out var error).Should().BeFalse();

        (identity!.Subject, identity.Repository, identity.Owner, identity.Ref).Should().Be(("object-1", "app-1", "tenant-1", (string?)null));
        (fromGitLab!.Owner, fromGitLab.Ref, fromGitLab.Environment).Should().Be(("group/sub", "refs/tags/v1", "prod"));
        error.Should().Be("The token has no repository claim (project_path).");
    }

    [Test]
    [Arguments("sundews/Sundew.Base/.github/workflows/ci.yml@refs/heads/main", ".github/workflows/ci.yml")]
    [Arguments("sundews/shared/.github/workflows/reusable.yml@v1", "sundews/shared/.github/workflows/reusable.yml")]
    public void GitHub_workflow_paths_are_relative_to_the_repository(string workflowRef, string expected) =>
        ClaimMappings.WorkflowPath(workflowRef, "sundews/Sundew.Base/").Should().Be(expected);

    [Test]
    [Arguments("gitlab.example/group/project//.gitlab-ci.yml@refs/heads/main", ".gitlab-ci.yml")]
    [Arguments("gitlab.example/group/project//ci/release.yml@refs/tags/v1", "ci/release.yml")]
    public void GitLab_pipeline_files_are_read_from_the_config_uri(string uri, string expected) =>
        ClaimMappings.GitLabConfigPath(uri).Should().Be(expected);

    private static OidcSettings Settings(Dictionary<string, string?> values) =>
        OidcSettings.From(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

    private static JsonWebToken Token(IDictionary<string, object> claims) =>
        new(new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor { Claims = claims }));
}
