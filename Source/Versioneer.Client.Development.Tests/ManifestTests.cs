// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ManifestTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Client.Manifests;

/// <summary>The manifest writers keep everything but the version as it was.</summary>
public sealed class ManifestTests
{
    [Test]
    public async Task MSBuild_versions_are_replaced_in_place()
    {
        const string props = "<Project>\r\n  <PropertyGroup>\r\n    <Version>1.0.0</Version>\r\n    <Version Condition=\"'$(X)' == 'y'\">0.1</Version>\r\n  </PropertyGroup>\r\n</Project>\r\n";

        var updated = MsBuildManifest.WriteVersion(props, "1.2.5+abc");

        updated.Should().Be(props.Replace(">1.0.0<", ">1.2.5+abc<", StringComparison.Ordinal).Replace(">0.1<", ">1.2.5+abc<", StringComparison.Ordinal));
        await Task.CompletedTask;
    }

    [Test]
    public async Task An_MSBuild_version_is_added_to_the_first_unconditional_property_group()
    {
        const string csproj = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup Condition=\"'$(Configuration)' == 'Debug'\">\n    <DebugType>full</DebugType>\n  </PropertyGroup>\n  <PropertyGroup>\n    <TargetFramework>net11.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n";

        var updated = MsBuildManifest.WriteVersion(csproj, "2.0.0");

        updated.Should().Be(csproj.Replace("<TargetFramework>net11.0</TargetFramework>\n", "<TargetFramework>net11.0</TargetFramework>\n    <Version>2.0.0</Version>\n", StringComparison.Ordinal));
        await Task.CompletedTask;
    }

    [Test]
    public async Task An_MSBuild_file_without_property_groups_gets_one()
    {
        var updated = MsBuildManifest.WriteVersion("<Project>\n</Project>\n", "1.0.0");

        updated.Should().Be("<Project>\n  <PropertyGroup>\n    <Version>1.0.0</Version>\n  </PropertyGroup>\n</Project>\n");
        await Task.CompletedTask;
    }

    [Test]
    public async Task The_MSBuild_base_is_Version_then_VersionPrefix()
    {
        MsBuildManifest.ReadVersion("<Project><PropertyGroup><Version> 1.2 </Version></PropertyGroup></Project>", "a.props").Should().Be("1.2");
        MsBuildManifest.ReadVersion("<Project><PropertyGroup><VersionPrefix>3.4.0</VersionPrefix></PropertyGroup></Project>", "a.props").Should().Be("3.4.0");
        MsBuildManifest.ReadVersion("<Project />", "a.props").Should().BeNull();
        var withProperty = () => MsBuildManifest.ReadVersion("<Project><PropertyGroup><Version>$(Major).0</Version></PropertyGroup></Project>", "a.props");
        withProperty.Should().Throw<FormatException>().WithMessage("*MSBuild properties*");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Cargo_package_and_workspace_versions_are_written()
    {
        const string cargo = "[workspace.package]\r\nversion = \"0.1.0\" # shared\r\n\r\n[package]\r\nname = \"tool\"\r\nversion.workspace = true\r\n\r\n[dependencies]\r\nserde = { version = \"1\" }\r\n";

        var updated = CargoManifest.WriteVersion(cargo, "1.2.5", "Cargo.toml");

        updated.Should().Be(cargo.Replace("\"0.1.0\" # shared", "\"1.2.5\" # shared", StringComparison.Ordinal));
        CargoManifest.ReadVersion(updated).Should().Be("1.2.5");
        await Task.CompletedTask;
    }

    [Test]
    public async Task A_crate_without_a_version_gets_one_after_its_name()
    {
        const string cargo = "[package]\nname = \"tool\"\nedition = \"2021\"\n\n[dependencies]\nversion_check = \"0.9\"\n";

        var updated = CargoManifest.WriteVersion(cargo, "0.3.0", "Cargo.toml");

        updated.Should().Be("[package]\nname = \"tool\"\nversion = \"0.3.0\"\nedition = \"2021\"\n\n[dependencies]\nversion_check = \"0.9\"\n");
        await Task.CompletedTask;
    }

    [Test]
    public async Task A_member_crate_that_inherits_its_version_is_refused()
    {
        var write = () => CargoManifest.WriteVersion("[package]\nname = \"member\"\nversion.workspace = true\n", "1.0.0", "member/Cargo.toml");

        write.Should().Throw<FormatException>().WithMessage("*workspace root*");
        await Task.CompletedTask;
    }

    [Test]
    public async Task The_package_json_version_is_replaced_without_touching_the_rest()
    {
        const string json = "{\n  \"name\": \"@acme/tool\",\n  \"description\": \"Größe – ü\",\n  \"version\": \"0.0.0\",\n  \"dependencies\": { \"version\": \"x\" }\n}\n";

        var updated = PackageJsonManifest.WriteVersion(json, "1.2.5-u20261128-dev", "package.json");

        updated.Should().Be(json.Replace("\"version\": \"0.0.0\"", "\"version\": \"1.2.5-u20261128-dev\"", StringComparison.Ordinal));
        PackageJsonManifest.ReadVersion(updated, "package.json").Should().Be("1.2.5-u20261128-dev");
        await Task.CompletedTask;
    }

    [Test]
    public async Task A_missing_package_json_version_is_added_after_the_name()
    {
        const string json = "{\r\n    \"name\": \"tool\",\r\n    \"private\": true\r\n}";

        var updated = PackageJsonManifest.WriteVersion(json, "1.0.0", "package.json");

        updated.Should().Be("{\r\n    \"name\": \"tool\",\r\n    \"version\": \"1.0.0\",\r\n    \"private\": true\r\n}");
        await Task.CompletedTask;
    }

    [Test]
    public async Task A_byte_order_mark_is_kept()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("vnr-manifest-").FullName, "Directory.Build.props");
        try
        {
            File.WriteAllText(path, "<Project><PropertyGroup><Version>1.0</Version></PropertyGroup></Project>", new UTF8Encoding(true));

            Manifests.WriteVersion(path, "1.0.7");

            File.ReadAllBytes(path).AsSpan(0, 3).ToArray().Should().Equal(0xEF, 0xBB, 0xBF);
            Manifests.ReadVersion(path).Should().Be("1.0.7");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }

        await Task.CompletedTask;
    }

    [Test]
    [Arguments("pyproject.toml")]
    [Arguments("build.gradle")]
    public async Task Other_manifests_are_named_as_unsupported(string name)
    {
        var kind = () => Manifests.KindOf(name);

        kind.Should().Throw<FormatException>().WithMessage($"*{name}*");
        await Task.CompletedTask;
    }
}
