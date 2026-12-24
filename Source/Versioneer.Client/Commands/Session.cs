// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Session.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Collections.Generic;
using System.Net.Http;
using Versioneer.Client.Api;
using Versioneer.Client.Auth;
using Versioneer.Client.Configuration;
using Versioneer.Client.Runs;

/// <summary>The configuration, the CI run and a client, as one command uses them.</summary>
internal sealed class Session : IDisposable
{
    /// <summary>The environment variable holding the server's URL.</summary>
    public const string ServerVariable = "VERSIONEER_SERVER";

    private readonly HttpClient? http;
    private readonly HashSet<Guid> releasedLeases = [];

    private Session(CommandContext context, VersioneerConfig config, CiRun? run, Credentials credentials, HttpClient? http, VersioneerClient? client)
    {
        this.Context = context;
        this.Config = config;
        this.Run = run;
        this.Credentials = credentials;
        this.http = http;
        this.Client = client;
    }

    /// <summary>Gets the context.</summary>
    public CommandContext Context { get; }

    /// <summary>Gets the configuration (empty when there is no <c>versioneer.yml</c>).</summary>
    public VersioneerConfig Config { get; }

    /// <summary>Gets the CI run, or <c>null</c> outside CI.</summary>
    public CiRun? Run { get; }

    /// <summary>Gets the credentials.</summary>
    public Credentials Credentials { get; }

    /// <summary>Gets the HTTP client, for calls to other services (GitHub's API), or <c>null</c> without a server.</summary>
    public HttpClient? Http => this.http;

    /// <summary>Gets the client, or <c>null</c> when no server was needed.</summary>
    public VersioneerClient? Client { get; }

    /// <summary>Gets the client, or fails when no server is configured.</summary>
    public VersioneerClient RequireClient => this.Client ?? throw new FormatException($"No server: use --server, set {ServerVariable}, or set server in {VersioneerConfigReader.FileName}.");

    /// <summary>Creates a session.</summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <returns>The session.</returns>
    /// <exception cref="FormatException">An option or the configuration is invalid.</exception>
    public static Session Create(CommandContext context, ServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        var configPath = options.ConfigPath != null ? context.FullPath(options.ConfigPath) : VersioneerConfigReader.Find(context.WorkingDirectory);
        if (options.ConfigPath != null && !System.IO.File.Exists(configPath))
        {
            throw new FormatException($"The configuration '{options.ConfigPath}' doesn't exist.");
        }

        var config = configPath == null ? VersioneerConfig.Empty : VersioneerConfigReader.Load(configPath);
        var run = CiRun.Detect(context.Environment);
        var credentials = Credentials.Resolve(options.KeyId, options.PrivateKey == null ? null : context.FullPath(options.PrivateKey), context.Environment);
        var server = options.Server ?? (context.Environment(ServerVariable) is { Length: > 0 } fromEnvironment ? fromEnvironment : null) ?? config.Server;
        if (server == null)
        {
            return new Session(context, config, run, credentials, null, null);
        }

        if (!Uri.TryCreate(server.EndsWith('/') ? server : server + "/", UriKind.Absolute, out var baseAddress) || baseAddress.Scheme is not ("http" or "https"))
        {
            throw new FormatException($"'{server}' isn't a server URL.");
        }

        // Plan §11: a short timeout, longer in CI, where requests are also retried.
        var timeout = TimeSpan.FromSeconds(options.TimeoutSeconds ?? (run != null ? 10 : 5));
        var http = context.Handler == null ? new HttpClient() : new HttpClient(context.Handler, false);
        http.BaseAddress = baseAddress;
        http.Timeout = timeout;
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"vnr/{typeof(Session).Assembly.GetName().Version?.ToString(3) ?? "0"}");
        var client = new VersioneerClient(http, credentials, run?.RunId, run != null, context.Delay, context.WorkingDirectory);
        return new Session(context, config, run, credentials, http, client);
    }

    /// <summary>Gets the package from the option or the configuration.</summary>
    /// <param name="option">The option.</param>
    /// <returns>The package.</returns>
    /// <exception cref="FormatException">There is none.</exception>
    public string Package(string? option)
    {
        var package = option ?? this.Config.Package ?? throw new FormatException($"No package: give one, e.g. nuget/Sundew.Base, or set package in {VersioneerConfigReader.FileName}.");
        _ = VersioneerClient.ParsePackage(package);
        return package;
    }

    /// <summary>
    /// Resolves a path from the configuration file against its folder. The file is shared between systems, so a
    /// backslash separates folders everywhere; elsewhere than on Windows it would be part of a name.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns>The full path.</returns>
    public string ConfigRelative(string path) => System.IO.Path.GetFullPath(OperatingSystem.IsWindows() ? path : path.Replace('\\', '/'), this.Config.BaseDirectory);

    /// <summary>Notes that a lease was released in this session, so a later failure doesn't release it again.</summary>
    /// <param name="id">The lease's ID.</param>
    /// <returns><c>true</c> the first time; <c>false</c> when it was released already.</returns>
    public bool NoteReleased(Guid id) => this.releasedLeases.Add(id);

    /// <summary>Writes a line to standard error.</summary>
    /// <param name="message">The message.</param>
    public void Log(string message) => this.Context.Error.WriteLine(message);

    /// <inheritdoc/>
    public void Dispose() => this.http?.Dispose();
}

/// <summary>Options every command that talks to the server has.</summary>
/// <param name="Server">The <c>--server</c> option.</param>
/// <param name="ConfigPath">The <c>--config</c> option.</param>
/// <param name="KeyId">The <c>--key-id</c> option.</param>
/// <param name="PrivateKey">The <c>--private-key</c> option (a file).</param>
/// <param name="TimeoutSeconds">The <c>--timeout</c> option.</param>
internal sealed record ServerOptions(string? Server = null, string? ConfigPath = null, string? KeyId = null, string? PrivateKey = null, double? TimeoutSeconds = null);
