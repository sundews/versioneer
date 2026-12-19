// --------------------------------------------------------------------------------------------------------------------
// <copyright file="OutputAndKeyTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.Buffers.Text;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Client.Api;
using Versioneer.Client.Auth;
using Versioneer.Client.Commands;
using Versioneer.Client.Import;
using Versioneer.Client.Output;

/// <summary>Output formats, deploy keys and assertions, import sources and other small pieces.</summary>
public sealed class OutputAndKeyTests
{
    private static readonly VersionOutput Output = new("nuget", "Sundew.Base", "1.2.5", "1.2.5+abc", "production", true, "1.2", "three-part", "none", true, false, false);

    [Test]
    public async Task Output_formats_go_to_stdout_a_named_file_or_the_output_file()
    {
        var directory = Directory.CreateTempSubdirectory("vnr-output-").FullName;
        try
        {
            var outputFile = Path.Combine(directory, "github_output");
            var named = Path.Combine(directory, "named.txt");
            using var stdout = new StringWriter();

            OutputFormats.Write(
                ["{PackageId} {FullVersion}{NL}", ">|version={Version}{NL}", ">|major={VersionMajor}{NL}", $">{named}|{{DQ}}{{Metadata}}{{DQ}}"],
                outputFile,
                Output,
                stdout);

            stdout.ToString().Should().Be($"Sundew.Base 1.2.5+abc{Environment.NewLine}");
            File.ReadAllText(outputFile).Should().Be($"version=1.2.5{Environment.NewLine}major=1{Environment.NewLine}");
            File.ReadAllText(named).Should().Be("\"abc\"");
        }
        finally
        {
            Directory.Delete(directory, true);
        }

        await Task.CompletedTask;
    }

    [Test]
    public async Task Unknown_names_and_a_missing_output_file_are_errors()
    {
        var unknown = () => OutputFormats.Write(["{Verison}"], null, Output, TextWriter.Null);
        var noFile = () => OutputFormats.Write([">|{Version}"], null, Output, TextWriter.Null);

        unknown.Should().Throw<FormatException>().WithMessage("*{Verison}*Known names*");
        noFile.Should().Throw<FormatException>().WithMessage("*--output-file*");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Version_parts_follow_NuGet()
    {
        var values = OutputFormats.Values(Output with { Version = "1.2.3.4-u20261128-dev", FullVersion = "1.2.3.4-u20261128-dev" });

        OutputFormats.Format("{VersionMajor}.{VersionMinor}.{VersionPatch}.{VersionRevision} {VersionRelease} {IsStable} [{Metadata}]", values)
            .Should().Be("1.2.3.4 u20261128-dev true []");
        await Task.CompletedTask;
    }

    [Test]
    public async Task An_assertion_is_an_ES256_JWT_the_public_key_verifies()
    {
        var (privatePem, publicPem) = DeployKeys.Generate();
        using var key = DeployKeys.LoadPrivateKey(privatePem);
        var now = new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);

        var assertion = DeployKeys.CreateAssertion(key, "dk_123", "https://v.example/v1/auth/token", "42", "refs/heads/main", now);

        var parts = assertion.Split('.');
        using var verifier = ECDsa.Create();
        verifier.ImportFromPem(publicPem);
        verifier.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256).Should().BeTrue();
        using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]));
        using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
        header.RootElement.GetProperty("alg").GetString().Should().Be("ES256");
        header.RootElement.GetProperty("kid").GetString().Should().Be("dk_123");
        payload.RootElement.GetProperty("iss").GetString().Should().Be("dk_123");
        payload.RootElement.GetProperty("sub").GetString().Should().Be("dk_123");
        payload.RootElement.GetProperty("aud").GetString().Should().Be("https://v.example/v1/auth/token");
        payload.RootElement.GetProperty("exp").GetInt64().Should().Be(now.ToUnixTimeSeconds() + 60);
        payload.RootElement.GetProperty("run_id").GetString().Should().Be("42");
        payload.RootElement.GetProperty("ref").GetString().Should().Be("refs/heads/main");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Only_P256_private_keys_are_accepted()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var (_, publicPem) = DeployKeys.Generate();

        var wrongCurve = () => DeployKeys.LoadPrivateKey(p384.ExportPkcs8PrivateKeyPem());
        var publicOnly = () => DeployKeys.LoadPrivateKey(publicPem);

        wrongCurve.Should().Throw<FormatException>().WithMessage("*P-256*");
        publicOnly.Should().Throw<FormatException>();
        await Task.CompletedTask;
    }

    [Test]
    public async Task Credentials_come_from_the_environment_and_need_both_halves_of_a_key()
    {
        Credentials.Resolve(null, null, x => x == "VERSIONEER_TOKEN" ? "t" : null).Should().Be(new Credentials("t", null, null));
        Credentials.Resolve(null, null, x => x switch { "VERSIONEER_KEY_ID" => "dk_1", "VERSIONEER_PRIVATE_KEY" => "pem", _ => null })
            .Should().Be(new Credentials(null, "dk_1", "pem"));
        Credentials.Resolve(null, null, _ => null).IsAnonymous.Should().BeTrue();
        var half = () => Credentials.Resolve("admin", null, _ => null);
        half.Should().Throw<FormatException>().WithMessage("*both*");
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("v{Version}", "v1.2.3", "1.2.3")]
    [Arguments("v.{Version}", "v.1.2.3.4", "1.2.3.4")]
    [Arguments("{Version}", "2.0.0-beta.1", "2.0.0-beta.1")]
    [Arguments("tool-v{Version}", "tool-v0.3.0", "0.3.0")]
    [Arguments("v{Version}", "release", null)]
    [Arguments("v{Version}", "v.1.2.3", null)]
    [Arguments("{Version}", "feature/x", null)]
    public async Task Tag_formats_extract_the_version(string format, string tag, string? version)
    {
        var match = ImportSources.TagPattern(format).Match(tag);

        (match.Success ? match.Groups["Version"].Value : null).Should().Be(version);
        await Task.CompletedTask;
    }

    [Test]
    public async Task Import_sources_are_feeds_git_or_file()
    {
        ImportSources.ParseFrom("git:").Should().Be(("git", "origin"));
        ImportSources.ParseFrom("git:https://example.com/r.git").Should().Be(("git", "https://example.com/r.git"));
        ImportSources.ParseFrom("file:versions.txt").Should().Be(("file", "versions.txt"));
        ImportSources.ParseFrom("nuget-v3:https://api.nuget.org/v3/index.json").Should().Be(("nuget-v3", "https://api.nuget.org/v3/index.json"));
        ImportSources.ParseFrom("npm").Should().Be(("npm", string.Empty));
        ImportSources.ParseFrom("cargo-sparse:sparse+https://index.crates.io/").Should().Be(("cargo-sparse", "sparse+https://index.crates.io/"));
        var notYet = () => ImportSources.ParseFrom("pypi-simple:https://pypi.org/simple/");
        notYet.Should().Throw<FormatException>().WithMessage("*pypi-simple feeds isn't supported yet*");
        var unknown = () => ImportSources.ParseFrom("svn:https://example.com/repo");
        unknown.Should().Throw<FormatException>().WithMessage("*isn't an import source*nuget-v3[:<url>]*");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Credentials_are_removed_from_git_URLs()
    {
        ImportSources.WithoutCredentials("https://user:secret@example.com/org/repo.git").Should().Be("https://example.com/org/repo.git");
        ImportSources.WithoutCredentials("git@github.com:org/repo.git").Should().Be("git@github.com:org/repo.git");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Version_lists_are_lines_or_JSON()
    {
        var directory = Directory.CreateTempSubdirectory("vnr-list-").FullName;
        try
        {
            var lines = Path.Combine(directory, "versions.txt");
            File.WriteAllText(lines, "# exported\n1.0.0\r\n\n1.0.1\n1.0.0\n");
            var json = Path.Combine(directory, "versions.json");
            File.WriteAllText(json, """{ "versions": ["1.0.0", { "version": "1.1.0", "state": "unlisted", "publishedAt": "2026-01-02T03:04:05Z" }] }""");

            ImportSources.ReadFile(lines).Versions.Should().Equal(new ImportedVersion("1.0.0"), new ImportedVersion("1.0.1"));
            var fromJson = ImportSources.ReadFile(json).Versions;
            fromJson.Should().HaveCount(2);
            fromJson[1].State.Should().Be("unlisted");
            fromJson[1].PublishedAt.Should().Be(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        }
        finally
        {
            Directory.Delete(directory, true);
        }

        await Task.CompletedTask;
    }

    [Test]
    [Arguments("1y", "2027-11-28")]
    [Arguments("6m", "2027-05-28")]
    [Arguments("90d", "2027-02-26")]
    [Arguments("2027-01-15", "2027-01-15")]
    public async Task Expiry_is_a_date_or_a_duration(string value, string expected)
    {
        var now = new DateTimeOffset(2026, 11, 28, 0, 0, 0, TimeSpan.Zero);

        DeployKeyCommands.ParseExpiry(value, now).Date.Should().Be(DateTime.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));
        await Task.CompletedTask;
    }
}
