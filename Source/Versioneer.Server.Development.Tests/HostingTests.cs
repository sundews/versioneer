// --------------------------------------------------------------------------------------------------------------------
// <copyright file="HostingTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using TUnit.Core;
using Versioneer.Development.Testing;

/// <summary>What running in a container needs (plan Phase 6): secret files, the health check, and proxies.</summary>
public sealed class HostingTests
{
    [Test]
    public void Secret_files_override_the_environment_but_not_the_command_line()
    {
        var directory = Directory.CreateTempSubdirectory("versioneer-secrets-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(directory, "ConnectionStrings__Versioneer"), "Host=db;Password=secret\n");
            File.WriteAllText(Path.Combine(directory, "Versioneer__Auth__SigningKey"), "-----BEGIN PRIVATE KEY-----\nabc\n-----END PRIVATE KEY-----\n");
            File.WriteAllText(Path.Combine(directory, "Versioneer__PublicUrl"), "https://from-file");
            File.WriteAllText(Path.Combine(directory, ".hidden"), "x");
            var builder = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Versioneer"] = "Host=env" })
                .AddCommandLine(["--Versioneer:PublicUrl=https://from-args"]);

            var keys = SecretFiles.Add(builder, directory);
            var configuration = builder.Build();

            keys.Should().BeEquivalentTo(["ConnectionStrings:Versioneer", "Versioneer:Auth:SigningKey", "Versioneer:PublicUrl"]);
            configuration.GetConnectionString("Versioneer").Should().Be("Host=db;Password=secret");
            configuration["Versioneer:Auth:SigningKey"].Should().Be("-----BEGIN PRIVATE KEY-----\nabc\n-----END PRIVATE KEY-----");
            configuration["Versioneer:PublicUrl"].Should().Be("https://from-args");
            SecretFiles.Add(builder, Path.Combine(directory, "missing")).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    [Arguments(null, null, "http://127.0.0.1:8080/health/ready")]
    [Arguments(null, "5080;5081", "http://127.0.0.1:5080/health/ready")]
    [Arguments("/health/live", "9000", "http://127.0.0.1:9000/health/live")]
    [Arguments("http://versioneer:8080/health/live", null, "http://versioneer:8080/health/live")]
    public void The_health_check_asks_the_local_server(string? target, string? ports, string expected) =>
        HealthCheck.Url(target, ports).ToString().Should().Be(expected);

    [Test]
    [RequiresPostgres]
    public async Task The_health_check_reports_a_running_and_a_missing_server()
    {
        await using var database = await ScratchDatabase.CreateAsync();
        await using var server = await ServerInstance.StartAsync(database.ConnectionString);
        using var error = new StringWriter();

        var running = await HealthCheck.RunAsync(new Uri(server.Client.BaseAddress!, "/health/ready").ToString(), error, CancellationToken.None);
        var missing = await HealthCheck.RunAsync("http://127.0.0.1:9/health/ready", error, CancellationToken.None);

        running.Should().Be(0);
        missing.Should().Be(1);
        error.ToString().Should().Contain("http://127.0.0.1:9/health/ready");
    }

    [Test]
    public async Task A_database_that_cannot_be_reached_is_waited_for_until_the_timeout()
    {
        var started = System.Diagnostics.Stopwatch.StartNew();

        var start = async () => await ServerInstance.StartAsync("Host=127.0.0.1;Port=9;Username=x;Password=x;Database=x;Timeout=1", false, "--Versioneer:Database:StartupTimeoutSeconds=3");

        await start.Should().ThrowAsync<Npgsql.NpgsqlException>();
        started.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(2)).And.BeLessThan(TimeSpan.FromSeconds(30));
    }

    [Test]
    [RequiresPostgres]
    public async Task Forwarded_addresses_are_used_only_from_known_proxy_networks()
    {
        await using var database = await ScratchDatabase.CreateAsync();
        await using var behindProxy = await ServerInstance.StartAsync(database.ConnectionString, false, "--Versioneer:ForwardedHeaders:KnownNetworks:0=127.0.0.0/8");
        var admin = await behindProxy.AdminTokenAsync();
        await behindProxy.SendAsync(HttpMethod.Post, "/v1/accounts", new JsonObject { ["name"] = "acme", ["kind"] = "organization" }, admin);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var created = await behindProxy.SendAsync(
            HttpMethod.Post,
            "/v1/accounts/acme/deploy-keys",
            new JsonObject
            {
                ["name"] = "office",
                ["publicKey"] = key.ExportSubjectPublicKeyInfoPem(),
                ["patterns"] = new JsonArray("nuget/Acme*"),
                ["allowedNetworks"] = new JsonArray("10.20.0.0/16"),
                ["expiresAt"] = DateTime.UtcNow.AddDays(30).ToString("O"),
            },
            admin);
        var keyId = created.Body.GetProperty("id").GetString()!;

        var direct = await behindProxy.TokenAsync(key, keyId);
        var forwarded = await TokenFromAsync(behindProxy, key, keyId, "10.20.1.5");
        var elsewhere = await TokenFromAsync(behindProxy, key, keyId, "192.0.2.7");
        var badNetwork = async () => await ServerInstance.StartAsync(database.ConnectionString, false, "--Versioneer:ForwardedHeaders:KnownNetworks:0=10.0.0.0");

        direct.Status.Should().Be(401);
        forwarded.Should().Be(200);
        elsewhere.Should().Be(401);
        await badNetwork.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'10.0.0.0' isn't a CIDR range*");
    }

    private static async Task<int> TokenFromAsync(ServerInstance server, ECDsa key, string keyId, string forwardedFor)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(server.TokenUrl))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
                ["client_assertion"] = TestKeys.Assertion(key, keyId, server.TokenUrl),
            }),
        };
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        using var response = await server.Client.SendAsync(request);
        return (int)response.StatusCode;
    }
}
