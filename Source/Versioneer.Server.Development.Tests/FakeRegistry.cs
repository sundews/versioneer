// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FakeRegistry.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Versioneer.Feeds;

/// <summary>
/// An npm registry and a NuGet v3 feed for tests, on a free loopback port: npm packuments, and a NuGet service index,
/// flat container and registration. Packages and their versions' states can be changed while it runs, and it can be
/// made to fail.
/// </summary>
public sealed class FakeRegistry : IAsyncDisposable
{
    /// <summary>When the first version was published; each further one a day later.</summary>
    public static readonly DateTimeOffset FirstPublished = new(2024, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private const string Json = "application/json";

    private readonly WebApplication app;
    private readonly Lock gate = new();
    private readonly Dictionary<string, List<(string Version, FeedVersionState State)>> packages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> authorizations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> redirects = new(StringComparer.Ordinal);
    private readonly List<(string Path, string? Authorization)> requests = [];

    private FakeRegistry(WebApplication app)
    {
        this.app = app;
    }

    /// <summary>Gets the base URL, e.g. <c>http://127.0.0.1:5123</c>.</summary>
    public string Url { get; private set; } = string.Empty;

    /// <summary>Gets the npm registry's URL.</summary>
    public string NpmUrl => this.Url + "/npm";

    /// <summary>Gets the NuGet service index's URL.</summary>
    public string NuGetUrl => this.Url + "/nuget/v3/index.json";

    /// <summary>Gets or sets a value indicating whether every request answers 500.</summary>
    public bool FailAll { get; set; }

    /// <summary>Gets or sets a value indicating whether every request answers 401, as a feed that wants credentials does.</summary>
    public bool RequireCredentials { get; set; }

    /// <summary>Gets or sets a value indicating whether the NuGet registration answers 500.</summary>
    public bool FailRegistration { get; set; }

    /// <summary>Gets or sets how long every request waits before it is answered, as a slow registry does.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>Gets the requests answered so far: their paths and the Authorization headers they had.</summary>
    public IReadOnlyList<(string Path, string? Authorization)> Requests
    {
        get
        {
            lock (this.gate)
            {
                return [.. this.requests];
            }
        }
    }

    /// <summary>Starts a registry on a free local port.</summary>
    /// <returns>The registry.</returns>
    public static async Task<FakeRegistry> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder(["--urls=http://127.0.0.1:0"]);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        var app = builder.Build();
        var registry = new FakeRegistry(app);
        app.Use(async (context, next) =>
        {
            if (registry.Delay > TimeSpan.Zero)
            {
                await Task.Delay(registry.Delay);
            }

            if (registry.FailAll)
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                return;
            }

            if (registry.RequireCredentials)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            var path = context.Request.Path.Value ?? string.Empty;
            var authorization = context.Request.Headers.Authorization.Count == 0 ? null : context.Request.Headers.Authorization.ToString();
            string? required;
            string? location;
            lock (registry.gate)
            {
                registry.requests.Add((path, authorization));
                required = registry.authorizations.Where(x => path.StartsWith(x.Key, StringComparison.Ordinal)).Select(x => x.Value).FirstOrDefault();
                location = registry.redirects.GetValueOrDefault(path);
            }

            if (required != null && authorization != required)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            if (location != null)
            {
                context.Response.Redirect(location);
                return;
            }

            await next(context);
        });
        app.MapGet("/npm/{name}", (string name) => registry.Packument("npm:" + name));
        app.MapGet("/nuget/v3/index.json", registry.ServiceIndex);
        app.MapGet("/nuget/flat/{id}/index.json", (string id) => registry.FlatContainer("nuget:" + id));
        app.MapGet("/nuget/registration/{id}/index.json", (string id) => registry.Registration("nuget:" + id));
        await app.StartAsync();
        registry.Url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/');
        return registry;
    }

    /// <summary>Adds an npm package with listed versions, or more versions to one.</summary>
    /// <param name="name">The name.</param>
    /// <param name="versions">The versions.</param>
    public void AddNpm(string name, params string[] versions) => this.Add("npm:" + name, versions);

    /// <summary>Adds a NuGet package with listed versions, or more versions to one.</summary>
    /// <param name="id">The ID.</param>
    /// <param name="versions">The versions.</param>
    public void AddNuGet(string id, params string[] versions) => this.Add("nuget:" + id, versions);

    /// <summary>Changes an npm version's state; <see cref="FeedVersionState.Unpublished"/> leaves it only in <c>time</c>.</summary>
    /// <param name="name">The name.</param>
    /// <param name="version">The version.</param>
    /// <param name="state">The state.</param>
    public void SetNpmState(string name, string version, FeedVersionState state) => this.SetState("npm:" + name, version, state);

    /// <summary>Changes a NuGet version's state; <see cref="FeedVersionState.Unlisted"/> is <c>listed: false</c>.</summary>
    /// <param name="id">The ID.</param>
    /// <param name="version">The version.</param>
    /// <param name="state">The state.</param>
    public void SetNuGetState(string id, string version, FeedVersionState state) => this.SetState("nuget:" + id, version, state);

    /// <summary>Makes the requests whose paths start with a prefix answer 401 unless they have an Authorization header.</summary>
    /// <param name="pathPrefix">The path prefix, e.g. <c>/npm/private-tool</c> or <c>/nuget/</c>.</param>
    /// <param name="authorization">The Authorization header they need, e.g. <c>Bearer abc</c>.</param>
    public void RequireAuthorization(string pathPrefix, string authorization)
    {
        lock (this.gate)
        {
            this.authorizations[pathPrefix] = authorization;
        }
    }

    /// <summary>Makes a path answer 302 to another URL, after the authorization it needs is checked.</summary>
    /// <param name="path">The path, e.g. <c>/npm/moved-tool</c>.</param>
    /// <param name="location">Where it redirects to.</param>
    public void Redirect(string path, string location)
    {
        lock (this.gate)
        {
            this.redirects[path] = location;
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await this.app.StopAsync();
        await this.app.DisposeAsync();
    }

    private static string Published(int index) => FirstPublished.AddDays(index).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private void Add(string key, string[] versions)
    {
        lock (this.gate)
        {
            if (!this.packages.TryGetValue(key, out var list))
            {
                this.packages[key] = list = [];
            }

            list.AddRange(versions.Select(x => (x, FeedVersionState.Listed)));
        }
    }

    private void SetState(string key, string version, FeedVersionState state)
    {
        lock (this.gate)
        {
            var list = this.packages[key];
            var index = list.FindIndex(x => x.Version == version);
            list[index] = (version, state);
        }
    }

    private List<(string Version, FeedVersionState State)>? Find(string key)
    {
        lock (this.gate)
        {
            return this.packages.TryGetValue(key, out var list) ? [.. list] : null;
        }
    }

    private IResult Packument(string key)
    {
        if (this.Find(key) is not { } versions)
        {
            return Results.NotFound();
        }

        var listed = new JsonObject();
        var time = new JsonObject { ["created"] = Published(0), ["modified"] = Published(versions.Count) };
        for (var i = 0; i < versions.Count; i++)
        {
            var (version, state) = versions[i];
            if (state != FeedVersionState.Unpublished)
            {
                listed[version] = new JsonObject { ["name"] = key["npm:".Length..], ["version"] = version };
            }

            time[version] = Published(i);
        }

        return Results.Text(new JsonObject { ["name"] = key["npm:".Length..], ["versions"] = listed, ["time"] = time }.ToJsonString(), Json);
    }

    private IResult ServiceIndex() => Results.Text(
        new JsonObject
        {
            ["version"] = "3.0.0",
            ["resources"] = new JsonArray(
                new JsonObject { ["@id"] = this.Url + "/nuget/flat/", ["@type"] = "PackageBaseAddress/3.0.0" },
                new JsonObject { ["@id"] = this.Url + "/nuget/registration/", ["@type"] = "RegistrationsBaseUrl/3.6.0" }),
        }.ToJsonString(),
        Json);

    private IResult FlatContainer(string key) =>
        this.Find(key) is { } versions
            ? Results.Text(new JsonObject { ["versions"] = new JsonArray([.. versions.Select(x => (JsonNode)x.Version.ToLowerInvariant())]) }.ToJsonString(), Json)
            : Results.NotFound();

    private IResult Registration(string key)
    {
        if (this.FailRegistration)
        {
            return Results.StatusCode(StatusCodes.Status500InternalServerError);
        }

        if (this.Find(key) is not { } versions)
        {
            return Results.NotFound();
        }

        var leaves = new JsonArray();
        for (var i = 0; i < versions.Count; i++)
        {
            var (version, state) = versions[i];
            leaves.Add(new JsonObject
            {
                ["catalogEntry"] = new JsonObject
                {
                    ["id"] = key["nuget:".Length..],
                    ["version"] = version,
                    ["listed"] = state == FeedVersionState.Listed,
                    ["published"] = Published(i),
                },
            });
        }

        var page = new JsonObject
        {
            ["@id"] = $"{this.Url}/nuget/registration/{key["nuget:".Length..].ToLowerInvariant()}/index.json#page",
            ["count"] = versions.Count,
            ["items"] = leaves,
        };
        return Results.Text(new JsonObject { ["count"] = 1, ["items"] = new JsonArray(page) }.ToJsonString(), Json);
    }
}
