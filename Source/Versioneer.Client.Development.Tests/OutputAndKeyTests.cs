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
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Client.Auth;
using Versioneer.Client.Commands;
using Versioneer.Client.Output;

/// <summary>Output formats, key pairs and assertions, and other small pieces.</summary>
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
        var (privatePem, publicPem) = KeyPairs.Generate();
        using var key = KeyPairs.LoadPrivateKey(privatePem);
        var now = new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);

        var assertion = KeyPairs.CreateAssertion(key, "admin", "https://v.example/v1/auth/token", now);

        var parts = assertion.Split('.');
        using var verifier = ECDsa.Create();
        verifier.ImportFromPem(publicPem);
        verifier.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256).Should().BeTrue();
        using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]));
        using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
        header.RootElement.GetProperty("alg").GetString().Should().Be("ES256");
        header.RootElement.GetProperty("kid").GetString().Should().Be("admin");
        payload.RootElement.GetProperty("iss").GetString().Should().Be("admin");
        payload.RootElement.GetProperty("sub").GetString().Should().Be("admin");
        payload.RootElement.GetProperty("aud").GetString().Should().Be("https://v.example/v1/auth/token");
        payload.RootElement.GetProperty("exp").GetInt64().Should().Be(now.ToUnixTimeSeconds() + 60);
        payload.RootElement.EnumerateObject().Select(x => x.Name).Should().BeEquivalentTo("iss", "sub", "aud", "iat", "nbf", "exp", "jti");
        await Task.CompletedTask;
    }

    [Test]
    [Arguments(5, 65)]
    [Arguments(180, 240)]
    [Arguments(600, 300)]
    public async Task An_assertion_outlives_the_request_that_carries_it_up_to_the_server_s_limit(int timeout, int lifetime)
    {
        using var key = KeyPairs.LoadPrivateKey(KeyPairs.Generate().PrivateKeyPem);
        var now = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

        var assertion = KeyPairs.CreateAssertion(key, "admin", "https://v.example/v1/auth/token", now, TimeSpan.FromSeconds(timeout));

        using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(assertion.Split('.')[1]));
        payload.RootElement.GetProperty("exp").GetInt64().Should().Be(now.ToUnixTimeSeconds() + lifetime);
        await Task.CompletedTask;
    }

    [Test]
    public async Task Only_P256_private_keys_are_accepted()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var (_, publicPem) = KeyPairs.Generate();

        var wrongCurve = () => KeyPairs.LoadPrivateKey(p384.ExportPkcs8PrivateKeyPem());
        var publicOnly = () => KeyPairs.LoadPrivateKey(publicPem);

        wrongCurve.Should().Throw<FormatException>().WithMessage("*P-256*");
        publicOnly.Should().Throw<FormatException>();
        await Task.CompletedTask;
    }

    [Test]
    public async Task A_generated_private_key_is_readable_by_its_owner_only_also_over_an_existing_file()
    {
        var directory = Directory.CreateTempSubdirectory("vnr-key-").FullName;
        try
        {
            var context = new CommandContext { Out = TextWriter.Null, Error = TextWriter.Null, Environment = _ => null, WorkingDirectory = directory };
            var path = Path.Combine(directory, "admin.pem");
            File.WriteAllText(path, new string('x', 5000));

            var refused = () => KeyCommands.Generate(context, new GenerateKeyOptions("admin"));
            refused.Should().Throw<FormatException>().WithMessage("*--force*");
            KeyCommands.Generate(context, new GenerateKeyOptions("admin", true)).Should().Be(0);

            using var key = KeyPairs.LoadPrivateKey(File.ReadAllText(path));
            key.KeySize.Should().Be(256);
            if (!OperatingSystem.IsWindows())
            {
                File.GetUnixFileMode(path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }

        await Task.CompletedTask;
    }

    [Test]
    public async Task Credentials_come_from_the_environment_and_need_both_halves_of_a_key()
    {
        Credentials.Resolve(null, null, x => x == "VERSIONEER_TOKEN" ? "t" : null).Should().Be(new Credentials("t", null, null));
        Credentials.Resolve(null, null, x => x switch { "VERSIONEER_KEY_ID" => "admin", "VERSIONEER_PRIVATE_KEY" => "pem", _ => null })
            .Should().Be(new Credentials(null, "admin", "pem"));
        Credentials.Resolve(null, null, _ => null).IsAnonymous.Should().BeTrue();
        var half = () => Credentials.Resolve("admin", null, _ => null);
        half.Should().Throw<FormatException>().WithMessage("*both*");
        await Task.CompletedTask;
    }
}
