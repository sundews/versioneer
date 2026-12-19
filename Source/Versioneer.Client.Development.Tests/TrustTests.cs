// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TrustTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.Collections.Generic;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Client.Auth;
using Versioneer.Client.Configuration;

/// <summary>Trusted publishing on the client (plan §7.1): finding the CI job's OIDC token, and trust policy files.</summary>
public sealed class TrustTests
{
    [Test]
    public void The_OIDC_token_source_is_detected_from_the_CI_system()
    {
        IdTokenSource.Detect(Env(new() { ["VERSIONEER_ID_TOKEN"] = "eyJ", ["ACTIONS_ID_TOKEN_REQUEST_URL"] = "https://x" }))!.Kind.Should().Be(IdTokenKind.Variable);
        IdTokenSource.Detect(Env(new() { ["ACTIONS_ID_TOKEN_REQUEST_URL"] = "https://x", ["ACTIONS_ID_TOKEN_REQUEST_TOKEN"] = "t" }))
            .Should().Be(new IdTokenSource(IdTokenKind.GitHub, null, "https://x", "t", null));
        IdTokenSource.Detect(Env(new() { ["BUILDKITE"] = "true", ["BUILDKITE_AGENT_ACCESS_TOKEN"] = "a", ["VERSIONEER_AUDIENCE"] = "aud" }))
            .Should().Be(new IdTokenSource(IdTokenKind.Buildkite, null, null, null, "aud"));
        IdTokenSource.Detect(Env(new() { ["CIRCLECI"] = "true", ["CIRCLE_OIDC_TOKEN_V2"] = "c" }))!.Kind.Should().Be(IdTokenKind.CircleCi);
        IdTokenSource.Detect(Env(new() { ["CIRCLECI"] = "true" })).Should().BeNull();
        IdTokenSource.Detect(Env(new() { ["ACTIONS_ID_TOKEN_REQUEST_URL"] = "https://x" })).Should().BeNull();
    }

    [Test]
    public void A_deploy_key_or_token_wins_over_the_OIDC_token()
    {
        var oidc = new Dictionary<string, string?> { ["VERSIONEER_ID_TOKEN"] = "eyJ" };

        Credentials.Resolve(null, null, Env(new(oidc) { ["VERSIONEER_KEY_ID"] = "dk_1", ["VERSIONEER_PRIVATE_KEY"] = "pem" })).KeyId.Should().Be("dk_1");
        Credentials.Resolve(null, null, Env(new(oidc) { ["VERSIONEER_TOKEN"] = "access" })).Should().Be(new Credentials("access", null, null));
        Credentials.Resolve(null, null, Env(oidc)).IdToken!.Value.Should().Be("eyJ");
        Credentials.Resolve(null, null, Env(new() { ["GITHUB_ACTIONS"] = "true" })).Hint.Should().Contain("permissions: id-token: write");
        Credentials.Resolve(null, null, Env([])).IsAnonymous.Should().BeTrue();
    }

    [Test]
    public void A_trust_file_is_read_with_single_values_or_lists()
    {
        var file = TrustFileReader.Parse(
            """
            account: sundews
            package: nuget/Sundew*
            policies:
              - name: github-release
                issuer: github
                match:
                  repository: sundews/Sundew.Packaging
                  workflow: .github/workflows/dotnet.yml
                  ref: ["refs/heads/release/*", "refs/tags/release"]
                  ownerId: "123"
                allow: [stable, prerelease, bump]
              - name: branches
                issuer: github
                match: { repository: "sundews/*" }
                allow: prerelease
            """,
            "trust.yml");

        file.Account.Should().Be("sundews");
        file.Package.Should().Be("nuget/Sundew*");
        file.Policies.Should().HaveCount(2);
        var release = file.Policies[0];
        (release.Name, release.Issuer, release.Match.Repository, release.Match.OwnerId, release.Match.RepositoryId).Should().Be(("github-release", "github", "sundews/Sundew.Packaging", "123", (string?)null));
        release.Match.Workflows.Should().Equal(".github/workflows/dotnet.yml");
        release.Match.Refs.Should().Equal("refs/heads/release/*", "refs/tags/release");
        release.Match.Environments.Should().BeNull();
        release.Allow.Should().Equal("stable", "prerelease", "bump");
        file.Policies[1].Allow.Should().Equal("prerelease");
        file.Policies[1].Match.Refs.Should().BeNull();
    }

    [Test]
    [Arguments("policies: []", "trust.yml: 'package' is required, e.g. nuget/Sundew*.")]
    [Arguments("package: nuget/A*\npolicy: []", "trust.yml: unknown setting 'policy'. Known: account, package, policies.")]
    [Arguments("package: nuget/A*\npolicies:\n  - name: x\n    issuer: github\n    match: { repository: a/b, branch: main }\n    allow: stable", "trust.yml: unknown setting 'policies.x.match.branch'. Known: repository, repositoryId, ownerId, workflow, ref, environment.")]
    [Arguments("package: nuget/A*\npolicies:\n  - name: x\n    issuer: github\n    match: { repository: a/b }", "trust.yml: policy 'x' needs 'allow': stable, prerelease and/or bump.")]
    [Arguments("package: nuget/A*\npolicies:\n  - name: x\n    match: { repository: a/b }\n    allow: stable", "trust.yml: policy 'x' needs an 'issuer', e.g. github.")]
    public void Mistakes_in_a_trust_file_are_explained(string yaml, string expected)
    {
        var action = () => TrustFileReader.Parse(yaml, "trust.yml");

        action.Should().Throw<FormatException>().WithMessage(expected);
    }

    private static Func<string, string?> Env(Dictionary<string, string?> values) => name => values.GetValueOrDefault(name);
}
