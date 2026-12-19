// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ConfigurationTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.IO;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Client.Configuration;

public sealed class ConfigurationTests
{
    // The example from the implementation plan, §10.1.
    private const string PlanExample = """
        server: https://versioneer.example.com
        package: nuget/Sundew.Packaging.Publish
        scheme: three-part
        base: { from: Source/Sundew.Packaging.Publish/Sundew.Packaging.Publish.csproj }
        stages:
          production:  { match: "refs/(heads/release/.+|tags/release)" }
          integration: { match: "refs/heads/(?:master|main).*", prerelease: "u{DateTime}-{Stage}" }
          development: { match: "refs/heads/(?:develop.*|feature/(?<Postfix>.+)|bugfix/(?<Postfix>.+))",
                         prerelease: "u{DateTime}-{Stage}-{Postfix}" }
        bump:
          commitMessage: { major: "=>\\s*major", minor: "=>\\s*minor" }
          input: VERSIONEER_BUMP
        write: [Directory.Build.props]
        """;

    [Test]
    public async Task The_plan_example_is_read_completely()
    {
        var config = VersioneerConfigReader.Parse(PlanExample, null);

        config.Server.Should().Be("https://versioneer.example.com");
        config.Package.Should().Be("nuget/Sundew.Packaging.Publish");
        config.Scheme.Should().Be("three-part");
        config.Base.Should().Be(new BaseSetting(null, "Source/Sundew.Packaging.Publish/Sundew.Packaging.Publish.csproj"));
        config.Stages.Should().HaveCount(3);
        config.Stages[0].Should().Be(new StageConfig("production", "refs/(heads/release/.+|tags/release)", null, null, null, null, null, null));
        config.Stages[1].Prerelease.Should().Be("u{DateTime}-{Stage}");
        config.Stages[2].Name.Should().Be("development");
        config.Bump!.CommitMessage.Should().ContainKey("major").WhoseValue.Should().Be(@"=>\s*major");
        config.Bump.Input.Should().Be("VERSIONEER_BUMP");
        config.Write.Should().Equal("Directory.Build.props");
        await Task.CompletedTask;
    }

    [Test]
    public async Task A_base_version_and_a_fallback_stage_are_read()
    {
        var config = VersioneerConfigReader.Parse(
            """
            base: "1.2"
            stages:
              release: { match: "refs/tags/v.*", stable: true }
              local:
            write: Cargo.toml
            """,
            null);

        config.Base.Should().Be(new BaseSetting("1.2", null));
        config.Stages[0].Stable.Should().BeTrue();
        config.Stages[1].Should().Be(new StageConfig("local", null, null, null, null, null, null, null));
        config.Write.Should().Equal("Cargo.toml");
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("pakage: nuget/A", "unknown setting 'pakage'")]
    [Arguments("stages: { main: { mtach: x } }", "unknown setting 'stages.main.mtach'")]
    [Arguments("bump: major", "never fixed in the file")]
    [Arguments("bump: { commitMessage: { huge: x } }", "unknown setting 'bump.commitMessage.huge'")]
    [Arguments("stages: [a, b]", "'stages' must map stage names")]
    [Arguments("base: [1, 2]", "'base' must be a version")]
    [Arguments("package: [a]", "'package' must be a single value")]
    [Arguments("stages: { main: { stable: maybe } }", "must be true or false")]
    [Arguments("package: \"unterminated", "versioneer.yml:")]
    public async Task Mistakes_are_reported_with_the_setting(string yaml, string message)
    {
        var parse = () => VersioneerConfigReader.Parse(yaml, null);

        parse.Should().Throw<FormatException>().WithMessage($"*{message}*");
        await Task.CompletedTask;
    }

    [Test]
    public async Task An_empty_file_is_an_empty_configuration()
    {
        var config = VersioneerConfigReader.Parse(string.Empty, "x/versioneer.yml");

        config.Package.Should().BeNull();
        config.Stages.Should().BeEmpty();
        config.Path.Should().Be("x/versioneer.yml");
        await Task.CompletedTask;
    }

    [Test]
    public async Task The_file_is_found_above_but_not_beyond_the_git_root()
    {
        var root = Directory.CreateTempSubdirectory("vnr-config-").FullName;
        try
        {
            var repository = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            var nested = Directory.CreateDirectory(Path.Combine(repository, "src", "lib")).FullName;
            Directory.CreateDirectory(Path.Combine(repository, ".git"));
            File.WriteAllText(Path.Combine(root, VersioneerConfigReader.FileName), "package: nuget/Outside");

            VersioneerConfigReader.Find(nested).Should().BeNull();

            File.WriteAllText(Path.Combine(repository, VersioneerConfigReader.FileName), "package: nuget/Inside");
            VersioneerConfigReader.Find(nested).Should().Be(Path.Combine(repository, VersioneerConfigReader.FileName));
        }
        finally
        {
            Directory.Delete(root, true);
        }

        await Task.CompletedTask;
    }
}
