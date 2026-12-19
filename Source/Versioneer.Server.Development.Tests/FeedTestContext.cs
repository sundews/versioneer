// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedTestContext.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Versioneer.Development.Testing;
using Versioneer.Server.Feeds;

/// <summary>
/// A fake registry, a scratch database and a server that may fetch from the registry (its loopback host allowed,
/// private addresses allowed), with the worker disabled so tests run its jobs themselves, and SQL to move time.
/// </summary>
public sealed class FeedTestContext : IAsyncDisposable
{
    /// <summary>The settings that let the server fetch from the fake registry.</summary>
    public static readonly string[] AllowLoopback = ["--Versioneer:Feeds:AllowedHosts:0=127.0.0.1", "--Versioneer:Feeds:AllowPrivateAddresses=true"];

    private readonly List<ServerInstance> servers = [];

    private FeedTestContext(FakeRegistry registry, ScratchDatabase database, NpgsqlDataSource dataSource)
    {
        this.Registry = registry;
        this.Database = database;
        this.DataSource = dataSource;
    }

    public FakeRegistry Registry { get; }

    public ScratchDatabase Database { get; }

    public NpgsqlDataSource DataSource { get; }

    public ServerInstance Server => this.servers[0];

    public string Admin { get; private set; } = string.Empty;

    /// <summary>Starts the registry, the database and a server.</summary>
    /// <param name="args">More server arguments, given the registry.</param>
    /// <returns>The context.</returns>
    public static async Task<FeedTestContext> StartAsync(Func<FakeRegistry, string[]>? args = null)
    {
        var registry = await FakeRegistry.StartAsync();
        var database = await ScratchDatabase.CreateAsync();
        var context = new FeedTestContext(registry, database, database.CreateDataSource());
        try
        {
            await context.StartServerAsync(args?.Invoke(registry) ?? []);
            context.Admin = await context.Server.AdminTokenAsync();
            return context;
        }
        catch
        {
            await context.DisposeAsync();
            throw;
        }
    }

    /// <summary>Starts another server instance on the same database.</summary>
    /// <param name="args">More server arguments.</param>
    /// <returns>The server.</returns>
    public async Task<ServerInstance> StartServerAsync(params string[] args)
    {
        var server = await ServerInstance.StartAsync(this.Database.ConnectionString, false, [.. AllowLoopback, .. args]);
        this.servers.Add(server);
        return server;
    }

    /// <summary>Runs one round of a server's worker now.</summary>
    /// <param name="server">The server, or <c>null</c> for the first.</param>
    /// <returns>How many jobs it claimed.</returns>
    public Task<int> RunJobsAsync(ServerInstance? server = null) =>
        (server ?? this.Server).Services.GetRequiredService<FeedWorker>().RunDueJobsAsync(CancellationToken.None);

    public Task<(int Status, JsonElement Body)> SendAsync(HttpMethod method, string path, JsonNode? body = null, bool asAdmin = true) =>
        this.Server.SendAsync(method, path, body, asAdmin ? this.Admin : null);

    public Task<(int Status, JsonElement Body)> PutFeedsAsync(string package, params JsonObject[] feeds) =>
        this.SendAsync(HttpMethod.Put, $"/v1/packages/{package}/feeds", new JsonObject { ["feeds"] = new JsonArray([.. feeds]) });

    public Task<(int Status, JsonElement Body)> SyncAsync(string package) =>
        this.SendAsync(HttpMethod.Post, $"/v1/packages/{package}/feeds:sync");

    /// <summary>Gets the next stable version for the stage <c>production</c>.</summary>
    public async Task<string> NextAsync(string package, string? baseVersion, string? bump = null)
    {
        var (status, body) = await this.SendAsync(
            HttpMethod.Post,
            $"/v1/packages/{package}/versions:next",
            new JsonObject { ["scheme"] = "three-part", ["base"] = baseVersion, ["bump"] = bump, ["stage"] = "production", ["isStable"] = true });
        return status == 200 ? body.GetProperty("version").GetString()! : throw new InvalidOperationException($"next: {status} {body}");
    }

    public async Task ExecuteAsync(string sql, params object?[] parameters)
    {
        await using var command = this.Command(sql, parameters);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAsync<T>(string sql, params object?[] parameters)
    {
        await using var command = this.Command(sql, parameters);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Reads an allocation's ID, feed status, when it was made and when its feeds were checked.</summary>
    public async Task<(long Id, string Status, DateTime CreatedAt, DateTime? CheckedAt)> AllocationAsync(string normalizedName, string version)
    {
        await using var command = this.Command(
            "select a.id, a.feed_status, a.created_at, a.feed_checked_at from allocations a join packages p on p.id = a.package_id where p.normalized_name = $1 and a.normalized_version = $2",
            normalizedName,
            version);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? (reader.GetInt64(0), reader.GetString(1), reader.GetDateTime(2), reader.IsDBNull(3) ? null : reader.GetDateTime(3))
            : throw new InvalidOperationException($"No allocation {version}.");
    }

    /// <summary>Reads the jobs of a kind.</summary>
    public async Task<List<(long Id, long PackageId, long? AllocationId, string? Key, DateTime RunAt, int Attempts)>> JobsAsync(string kind)
    {
        await using var command = this.Command("select id, package_id, allocation_id, key, run_at, attempts from jobs where kind = $1 order by id", kind);
        await using var reader = await command.ExecuteReaderAsync();
        var jobs = new List<(long, long, long?, string?, DateTime, int)>();
        while (await reader.ReadAsync())
        {
            jobs.Add((reader.GetInt64(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetDateTime(4), reader.GetInt32(5)));
        }

        return jobs;
    }

    /// <summary>Makes the jobs of a kind due now.</summary>
    public Task MakeDueAsync(string kind) => this.ExecuteAsync("update jobs set run_at = now() - interval '1 second', locked_until = null where kind = $1", kind);

    /// <summary>Moves an allocation back in time, as if it had been made that much earlier.</summary>
    public Task AgeAsync(long allocationId, TimeSpan by) => this.ExecuteAsync("update allocations set created_at = created_at - $2 where id = $1", allocationId, by);

    public async ValueTask DisposeAsync()
    {
        foreach (var server in this.servers)
        {
            await server.DisposeAsync();
        }

        await this.DataSource.DisposeAsync();
        await this.Database.DisposeAsync();
        await this.Registry.DisposeAsync();
    }

    private NpgsqlCommand Command(string sql, params object?[] parameters)
    {
        var command = this.DataSource.CreateCommand(sql);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = parameter ?? DBNull.Value });
        }

        return command;
    }
}
