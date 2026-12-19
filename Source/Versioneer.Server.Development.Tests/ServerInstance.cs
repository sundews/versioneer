// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ServerInstance.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

/// <summary>A real server instance (Kestrel on a free local port), as a separate VM would run it.</summary>
public sealed class ServerInstance : IAsyncDisposable
{
    private readonly WebApplication app;

    private ServerInstance(WebApplication app, HttpClient client)
    {
        this.app = app;
        this.Client = client;
    }

    public HttpClient Client { get; }

    /// <summary>Gets the server's services, e.g. its <c>FeedWorker</c>.</summary>
    public IServiceProvider Services => this.app.Services;

    public string TokenUrl => new Uri(this.Client.BaseAddress!, "/v1/auth/token").ToString();

    /// <summary>Gets the audience OIDC tokens are requested for: the server's URL.</summary>
    public string Audience => this.Client.BaseAddress!.ToString().TrimEnd('/');

    public static async Task<ServerInstance> StartAsync(string connectionString, bool allowAnonymous = false, params string[] extraArgs)
    {
        var app = ServerApp.Build(
        [
            "--urls=http://127.0.0.1:0",
            $"--ConnectionStrings:{ServerApp.ConnectionStringName}={connectionString}",
            $"--Versioneer:Api:AllowAnonymous={allowAnonymous}",
            $"--Versioneer:Auth:SigningKey={TestKeys.SigningKeyPem}",
            $"--Versioneer:Admin:PublicKey={TestKeys.AdminPublicKeyPem}",
            "--Logging:LogLevel:Default=Warning",

            // Tests drive the feed worker themselves (FeedWorker.RunDueJobsAsync), and never reach nuget.org; a test
            // that wants either turns it back on in its own arguments, which come later and win.
            "--Versioneer:Feeds:Worker:Enabled=false",
            "--Versioneer:Feeds:DefaultExpectedFeeds=false",
            .. extraArgs,
        ]);
        await ServerApp.InitializeAsync(app, CancellationToken.None);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new ServerInstance(app, new HttpClient { BaseAddress = new Uri(address) });
    }

    /// <summary>Gets an access token for a key.</summary>
    public async Task<(int Status, JsonElement Body)> TokenAsync(ECDsa key, string keyId, string? runId = null, string? audience = null, TimeSpan? lifetime = null) =>
        await this.TokenWithAssertionAsync(TestKeys.Assertion(key, keyId, audience ?? this.TokenUrl, runId, lifetime));

    public async Task<(int Status, JsonElement Body)> TokenWithAssertionAsync(string assertion)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
            ["client_assertion"] = assertion,
        });
        using var response = await this.Client.PostAsync(new Uri("/v1/auth/token", UriKind.Relative), content);
        return await ReadAsync(response);
    }

    /// <summary>Exchanges an OIDC token (RFC 8693).</summary>
    public async Task<(int Status, JsonElement Body)> ExchangeAsync(string subjectToken)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:token-exchange",
            ["subject_token"] = subjectToken,
            ["subject_token_type"] = "urn:ietf:params:oauth:token-type:jwt",
        });
        using var response = await this.Client.PostAsync(new Uri("/v1/auth/token", UriKind.Relative), content);
        return await ReadAsync(response);
    }

    /// <summary>Gets an admin access token.</summary>
    public async Task<string> AdminTokenAsync()
    {
        var (status, body) = await this.TokenAsync(TestKeys.Admin, "admin");
        return status == 200 ? body.GetProperty("access_token").GetString()! : throw new InvalidOperationException($"Admin token: {status} {body}");
    }

    public Task<(int Status, JsonElement Body)> NextAsync(string ecosystem, string name, JsonObject body, string? token = null) =>
        this.SendAsync(HttpMethod.Post, $"/v1/packages/{ecosystem}/{name}/versions:next", body, token);

    public async Task<(int Status, JsonElement Body)> SendAsync(HttpMethod method, string path, JsonNode? body = null, string? token = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (body != null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        if (token != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        using var response = await this.Client.SendAsync(request);
        return await ReadAsync(response);
    }

    public async ValueTask DisposeAsync()
    {
        this.Client.Dispose();
        await this.app.StopAsync();
        await this.app.DisposeAsync();
    }

    private static async Task<(int Status, JsonElement Body)> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(text.Length == 0 ? "{}" : text);
        return ((int)response.StatusCode, document.RootElement.Clone());
    }
}
