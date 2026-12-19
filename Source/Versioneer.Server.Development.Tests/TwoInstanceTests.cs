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
using NuGet.Versioning;
using TUnit.Core;
using Versioneer.Development.Testing;

/// <summary>Two server instances sharing one database, started together, as on two VMs (plan §12.1). Uses development access.</summary>
public sealed class TwoInstanceTests
{
    private ScratchDatabase? database;
    private ServerInstance? first;
    private ServerInstance? second;

    [Before(Test)]
    public async Task InitializeAsync()
    {
        if (TestDatabase.AdminConnectionString == null)
        {
            return;
        }

        // An empty database: both instances run the migrations at start-up, and only one applies them.
        this.database = await ScratchDatabase.CreateAsync();
        try
        {
            var instances = await Task.WhenAll(
                ServerInstance.StartAsync(this.database.ConnectionString, allowAnonymous: true),
                ServerInstance.StartAsync(this.database.ConnectionString, allowAnonymous: true));
            this.first = instances[0];
            this.second = instances[1];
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

        if (this.database != null)
        {
            await this.database.DisposeAsync();
            this.database = null;
        }
    }

    [Test]
    [RequiresPostgres]
    public async Task Parallel_stable_builds_on_two_instances_get_distinct_versions()
    {
        const int count = 40;
        (await this.first!.NextAsync("nuget", "Two.Instances", Stable("1.4"))).Status.Should().Be(200);

        var results = await Task.WhenAll(Enumerable.Range(0, count).Select(i =>
            (i % 2 == 0 ? this.first : this.second!).NextAsync("nuget", "Two.Instances", Stable(null))));

        results.Should().OnlyContain(x => x.Status == 200);
        var patches = results.Select(x => NuGetVersion.Parse(x.Body.GetProperty("version").GetString()!).Patch).Order().ToList();
        patches.Should().Equal(Enumerable.Range(1, count));
    }

    [Test]
    [RequiresPostgres]
    public async Task Rerun_on_the_other_instance_gets_the_same_version()
    {
        var body = Stable("2.0");
        body["runIdentity"] = "repo-1/run-55";

        var original = await this.first!.NextAsync("nuget", "Rerun.Package", body);
        var rerun = await this.second!.NextAsync("nuget", "Rerun.Package", (JsonObject)body.DeepClone());

        original.Body.GetProperty("version").GetString().Should().Be("2.0.0");
        rerun.Body.GetProperty("version").GetString().Should().Be("2.0.0");
        rerun.Body.GetProperty("reused").GetBoolean().Should().BeTrue();
    }

    [Test]
    [RequiresPostgres]
    public async Task Response_matches_the_API_sketch()
    {
        var body = Stable("1.2");
        body["metadata"] = "a1b2c3";

        var (status, result) = await this.first!.NextAsync("nuget", "Sketch.Package", body);

        status.Should().Be(200);
        result.GetProperty("version").GetString().Should().Be("1.2.0");
        result.GetProperty("fullVersion").GetString().Should().Be("1.2.0+a1b2c3");
        result.GetProperty("scheme").GetString().Should().Be("three-part");
        result.GetProperty("line").GetString().Should().Be("1.2");
        result.GetProperty("currentLine").GetString().Should().Be("1.2");
        result.GetProperty("allocated").GetBoolean().Should().BeTrue();
        result.GetProperty("reused").GetBoolean().Should().BeFalse();
        result.GetProperty("lineMoved").GetBoolean().Should().BeTrue();
    }

    [Test]
    [RequiresPostgres]
    public async Task Errors_are_problem_details_with_a_code()
    {
        var missingBase = await this.first!.NextAsync("nuget", "Error.Package", Stable(null));
        var unknownEcosystem = await this.first.NextAsync("cobol", "Error.Package", Stable("1.0"));
        var invalidVersion = await this.first.NextAsync("nuget", "Error.Package", Prerelease("1.0", "{Stage}-{Postfix}", "feature/x"));
        var badScheme = await this.first.NextAsync("nuget", "Error.Package", new JsonObject { ["scheme"] = "AutomaticLatestPatch", ["isStable"] = true });

        missingBase.Status.Should().Be(400);
        missingBase.Body.GetProperty("code").GetString().Should().Be("BaseRequired");
        unknownEcosystem.Status.Should().Be(404);
        invalidVersion.Status.Should().Be(422);
        invalidVersion.Body.GetProperty("code").GetString().Should().Be("InvalidVersion");
        badScheme.Status.Should().Be(400);
        badScheme.Body.GetProperty("code").GetString().Should().Be("InvalidRequest");
    }

    [Test]
    [RequiresPostgres]
    public async Task Readiness_checks_the_database()
    {
        using var response = await this.first!.Client.GetAsync(new Uri("/health/ready", UriKind.Relative));

        ((int)response.StatusCode).Should().Be(200);
    }

    [Test]
    [RequiresPostgres]
    public async Task Anonymous_requests_are_refused_unless_allowed()
    {
        await using var locked = await ServerInstance.StartAsync(this.database!.ConnectionString);

        var (status, _) = await locked.NextAsync("nuget", "Locked.Package", Stable("1.0"));

        status.Should().Be(401);
    }

    private static JsonObject Stable(string? baseVersion) => new()
    {
        ["scheme"] = "three-part",
        ["base"] = baseVersion,
        ["stage"] = "production",
        ["isStable"] = true,
    };

    private static JsonObject Prerelease(string baseVersion, string format, string postfix) => new()
    {
        ["scheme"] = "three-part",
        ["base"] = baseVersion,
        ["stage"] = "dev",
        ["isStable"] = false,
        ["prereleaseFormat"] = format,
        ["postfix"] = postfix,
    };
}
