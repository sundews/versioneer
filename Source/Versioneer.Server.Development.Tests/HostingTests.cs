// --------------------------------------------------------------------------------------------------------------------
// <copyright file="HostingTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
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
    [RequiresDatabase]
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
    [Arguments("postgres", "Host=127.0.0.1;Port=9;Username=x;Password=x;Database=x;Timeout=1")]
    [Arguments("SqlServer", "Server=tcp:127.0.0.1,9;User ID=x;Password=x;Database=x;Connect Timeout=1;Connect Retry Count=0")]
    [Arguments("sqlserver", "Server=tcp:no-such-host.invalid,1433;User ID=x;Password=x;Database=x;Connect Timeout=1;Connect Retry Count=0")]
    public async Task A_database_that_cannot_be_reached_is_waited_for_until_the_timeout(string provider, string connectionString)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();

        var start = async () => await ServerInstance.StartAsync(connectionString, false, $"--{ServerApp.ProviderKey}={provider}", "--Versioneer:Database:StartupTimeoutSeconds=3");

        await start.Should().ThrowAsync<DbException>();
        started.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(2)).And.BeLessThan(TimeSpan.FromSeconds(30));
    }

    [Test]
    [RequiresDatabase]
    public async Task Forwarded_addresses_are_used_only_from_known_proxy_networks()
    {
        // The rate limit per address shows which address the server sees: one request a minute for each.
        const string limit = "--Versioneer:RateLimits:PerAddressPerMinute=1";
        await using var database = await ScratchDatabase.CreateAsync();
        await using var behindProxy = await ServerInstance.StartAsync(database.ConnectionString, false, limit, "--Versioneer:ForwardedHeaders:KnownNetworks:0=127.0.0.0/8");
        await using var direct = await ServerInstance.StartAsync(database.ConnectionString, false, limit);

        var first = await InfoFromAsync(behindProxy, "10.20.1.5");
        var other = await InfoFromAsync(behindProxy, "192.0.2.7");
        var firstAgain = await InfoFromAsync(behindProxy, "10.20.1.5");
        var spoofed = await InfoFromAsync(direct, "10.20.1.5");
        var spoofedOther = await InfoFromAsync(direct, "192.0.2.7");
        var badNetwork = async () => await ServerInstance.StartAsync(database.ConnectionString, false, "--Versioneer:ForwardedHeaders:KnownNetworks:0=10.0.0.0");

        first.Should().Be(200);
        other.Should().Be(200, "the proxy forwarded another address");
        firstAgain.Should().Be(429);
        spoofed.Should().Be(200);
        spoofedOther.Should().Be(429, "without a known proxy the header is ignored: both requests come from the same address");
        await badNetwork.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'10.0.0.0' isn't a CIDR range*");
    }

    [Test]
    public async Task A_SQL_Server_port_that_hangs_up_is_waited_for_and_tried_again_each_time()
    {
        // As a published Docker port does while SQL Server starts. The pool would repeat its last error without trying.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var calls = 0;
        using var stop = new CancellationTokenSource();
        var hangUp = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                Interlocked.Increment(ref calls);
            }
        });
        var connectionString = $"Server=tcp:127.0.0.1,{((IPEndPoint)listener.LocalEndpoint).Port};User ID=x;Password=x;Database=x;Connect Timeout=5;Connect Retry Count=0";

        var start = async () => await ServerInstance.StartAsync(connectionString, false, $"--{ServerApp.ProviderKey}=sqlserver", "--Versioneer:Database:StartupTimeoutSeconds=5");

        await start.Should().ThrowAsync<DbException>();
        await stop.CancelAsync();
        await hangUp.ContinueWith(_ => { }, TaskScheduler.Default);
        calls.Should().BeGreaterThan(2);
    }

    [Test]
    [RequiresDatabase]
    public async Task With_StartFirst_the_server_answers_503_until_its_database_is_there()
    {
        await using var database = await ScratchDatabase.CreateAsync();
        await database.SetAvailableAsync(false);
        await using var server = await ServerInstance.StartAsync(database.ConnectionString, false, "--Versioneer:Database:StartFirst=true");

        (await server.SendAsync(HttpMethod.Get, "/v1/info")).Status.Should().Be(200);
        using (var live = await server.Client.GetAsync(new Uri("/health/live", UriKind.Relative)))
        {
            ((int)live.StatusCode).Should().Be(200);
        }

        using (var early = await server.Client.GetAsync(new Uri("/v1/accounts", UriKind.Relative)))
        {
            ((int)early.StatusCode).Should().Be(503);
            early.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(5));
            (await early.Content.ReadAsStringAsync()).Should().Contain("DatabaseUnavailable");
        }

        await database.SetAvailableAsync(true);
        var ready = 503;
        for (var attempt = 0; attempt < 120 && ready == 503; attempt++)
        {
            await Task.Delay(250);
            using var response = await server.Client.GetAsync(new Uri("/health/ready", UriKind.Relative));
            ready = (int)response.StatusCode;
        }

        ready.Should().Be(200);
        (await server.AdminTokenAsync()).Should().NotBeEmpty("the database is migrated");
    }

    [Test]
    public async Task Secret_files_come_from_the_named_folder_or_from_the_sites_own()
    {
        var application = Path.Combine(Path.GetTempPath(), "site");

        SecretFiles.FindDirectory("own", application).Should().Be(Path.Combine(application, "own"));
        SecretFiles.FindDirectory(string.Empty, application).Should().BeEmpty();
        if (OperatingSystem.IsWindows() || !Directory.Exists(SecretFiles.DefaultDirectory))
        {
            SecretFiles.FindDirectory(null, application).Should().Be(Path.Combine(application, "App_Data", "secrets"));
        }

        await Task.CompletedTask;
    }

    [Test]
    public async Task An_unknown_database_provider_is_refused()
    {
        var start = async () => await ServerInstance.StartAsync("x", false, $"--{ServerApp.ProviderKey}=oracle");

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("Versioneer:Database:Provider: 'oracle' isn't a provider. Use postgres or sqlserver.");
    }

    private static async Task<int> InfoFromAsync(ServerInstance server, string forwardedFor)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/v1/info", UriKind.Relative));
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        using var response = await server.Client.SendAsync(request);
        return (int)response.StatusCode;
    }
}
