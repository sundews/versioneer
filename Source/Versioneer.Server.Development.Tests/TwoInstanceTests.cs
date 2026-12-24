// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TwoInstanceTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Development.Testing;

/// <summary>Two server instances sharing one database, started together, as on two VMs (plan §12.1).</summary>
public sealed class TwoInstanceTests
{
    private ScratchDatabase? database;
    private FakeOidcIssuer? issuer;
    private ServerInstance? first;
    private ServerInstance? second;

    [Before(Test)]
    public async Task InitializeAsync()
    {
        if (!TestDatabase.IsConfigured())
        {
            return;
        }

        // An empty database: both instances run the migrations at start-up, and only one applies them.
        this.database = await ScratchDatabase.CreateAsync();
        try
        {
            this.issuer = await FakeOidcIssuer.StartAsync();
            var instances = await Task.WhenAll(
                ServerInstance.StartAsync(this.database.ConnectionString, false, this.issuer.ServerArguments()),
                ServerInstance.StartAsync(this.database.ConnectionString, false, this.issuer.ServerArguments()));
            this.first = instances[0];
            this.second = instances[1];
            var admin = await this.first.AdminTokenAsync();
            await this.first.SendAsync(HttpMethod.Post, "/v1/accounts", new JsonObject { ["name"] = "acme", ["kind"] = "organization" }, admin);
            var policy = new JsonObject
            {
                ["name"] = "ci",
                ["issuer"] = "github",
                ["match"] = new JsonObject { ["repository"] = "acme/Acme.Tool" },
                ["allow"] = new JsonArray("stable"),
            };
            var applied = await this.first.SendAsync(
                HttpMethod.Put,
                "/v1/accounts/acme/trust-policies",
                new JsonObject { ["package"] = "nuget/Acme*", ["policies"] = new JsonArray(policy) },
                admin);
            applied.Status.Should().Be(200, applied.Body.ToString());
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
        if (this.first != null)
        {
            await this.first.DisposeAsync();
            this.first = null;
        }

        if (this.second != null)
        {
            await this.second.DisposeAsync();
            this.second = null;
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
    }

    [Test]
    [RequiresDatabase]
    public async Task Parallel_leases_on_two_instances_line_up_behind_one_holder()
    {
        const int count = 20;
        var tokens = await Task.WhenAll(Enumerable.Range(0, count).Select(i => this.TokenAsync(this.Instance(i), $"{2000 + i}")));

        var results = await Task.WhenAll(Enumerable.Range(0, count).Select(i => this.Instance(i).TakeLeaseAsync("nuget", "Acme.Two", tokens[i])));

        results.Should().OnlyContain(x => x.Status == 200);
        results.Count(x => x.Body.GetProperty("state").GetString() == "held").Should().Be(1);
        results.Select(x => x.Body.GetProperty("position").GetInt32()).Should().BeEquivalentTo(Enumerable.Range(0, count));
        results.Select(x => x.Body.GetProperty("fence").GetInt64()).Should().BeEquivalentTo(Enumerable.Range(1, count).Select(x => (long)x));
    }

    [Test]
    [RequiresDatabase]
    public async Task The_same_run_on_the_other_instance_gets_its_lease_back()
    {
        var original = await this.first!.TakeLeaseAsync("nuget", "Acme.Rerun", await this.TokenAsync(this.first, "55"));
        var again = await this.second!.TakeLeaseAsync("nuget", "Acme.Rerun", await this.TokenAsync(this.second, "55"));

        original.Status.Should().Be(200, original.Body.ToString());
        again.Body.GetProperty("id").GetString().Should().Be(original.Body.GetProperty("id").GetString());
        again.Body.GetProperty("state").GetString().Should().Be("held");
    }

    [Test]
    [RequiresDatabase]
    public async Task Errors_are_problem_details_with_a_code()
    {
        var admin = await this.first!.AdminTokenAsync();
        var token = await this.TokenAsync(this.first, "56");

        var unknownEcosystem = await this.first.SendAsync(HttpMethod.Get, $"/v1/packages/cobol/Acme.Tool/leases/{Guid.NewGuid()}", token: admin);
        var invalidName = await this.first.SendAsync(HttpMethod.Get, $"/v1/packages/nuget/not%20a%20name/leases/{Guid.NewGuid()}", token: admin);
        var badCommit = await this.first.TakeLeaseAsync("nuget", "Acme.Error", token, "abc123");

        unknownEcosystem.Status.Should().Be(404);
        unknownEcosystem.Body.GetProperty("code").GetString().Should().Be("UnknownEcosystem");
        invalidName.Status.Should().Be(400);
        invalidName.Body.GetProperty("code").GetString().Should().Be("InvalidPackageName");
        badCommit.Status.Should().Be(400);
        badCommit.Body.GetProperty("code").GetString().Should().Be("InvalidRequest");
        badCommit.Body.GetProperty("detail").GetString().Should().Contain("abc123");
    }

    [Test]
    [RequiresDatabase]
    public async Task Readiness_checks_the_database()
    {
        using var response = await this.first!.Client.GetAsync(new Uri("/health/ready", UriKind.Relative));

        ((int)response.StatusCode).Should().Be(200);
    }

    private ServerInstance Instance(int index) => index % 2 == 0 ? this.first! : this.second!;

    /// <summary>Gets the access token of a CI run, exchanged on an instance: each has its own URL, so its own audience.</summary>
    private async Task<string> TokenAsync(ServerInstance server, string runId)
    {
        var (status, body) = await server.ExchangeAsync(this.issuer!.GitHubToken(server.Audience, runId: runId));
        status.Should().Be(200, body.ToString());
        return body.GetProperty("access_token").GetString()!;
    }
}
