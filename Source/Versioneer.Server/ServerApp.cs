// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ServerApp.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server;

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Leases;
using Versioneer.Domain.Names;
using Versioneer.Infrastructure;
using Versioneer.Infrastructure.Accounts;
using Versioneer.Infrastructure.Feeds;
using Versioneer.Infrastructure.Packages;
using Versioneer.Server.Api;
using Versioneer.Server.Auth;
using Versioneer.Server.Auth.Oidc;
using Versioneer.Server.Feeds;

/// <summary>Builds and initializes the server. Separate from <see cref="Program"/> so tests can start several instances.</summary>
public static partial class ServerApp
{
    /// <summary>The configuration key of the PostgreSQL connection string.</summary>
    public const string ConnectionStringName = "Versioneer";

    /// <summary>Builds the application.</summary>
    /// <param name="args">The command line arguments, which may override configuration (<c>--Key=Value</c>).</param>
    /// <returns>The application, not started.</returns>
    public static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        var configuration = builder.Configuration;
        SecretFiles.Add(configuration, Environment.GetEnvironmentVariable(SecretFiles.DirectoryVariable) ?? SecretFiles.DefaultDirectory);
        builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.TypeInfoResolverChain.Insert(0, ServerJsonContext.Default));
        builder.Services.AddProblemDetails();
        builder.Services.AddOpenApi(options => options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info.Title = "Versioneer";
            document.Info.Description = "A version authority for package builds. See Documentation/implementation-plan.md §9.";
            return Task.CompletedTask;
        }));

        var connectionString = configuration.GetConnectionString(ConnectionStringName);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"Set the PostgreSQL connection string ConnectionStrings:{ConnectionStringName} " +
                $"(environment variable ConnectionStrings__{ConnectionStringName}).");
        }

        var settings = AuthSettings.From(configuration);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(_ => SigningKeys.Load(settings, builder.Environment.IsDevelopment()));
        builder.Services.AddSingleton(_ => LoadProtectedNames(configuration));
        builder.Services.AddSingleton(_ => VersioneerDataSource.Create(connectionString));
        builder.Services.AddSingleton<IVersionStore>(services => new PostgresVersionStore(services.GetRequiredService<NpgsqlDataSource>()));
        builder.Services.AddSingleton(EcosystemRegistry.Default);
        builder.Services.AddSingleton(new LeaseSettings(
            TimeSpan.FromSeconds(configuration.GetValue("Versioneer:Leases:ExpirySeconds", (int)LeaseSettings.Default.Expiry.TotalSeconds)),
            TimeSpan.FromSeconds(configuration.GetValue("Versioneer:Leases:MaxHoldSeconds", (int)LeaseSettings.Default.MaxHold.TotalSeconds))));
        builder.Services.AddSingleton<NextVersionService>();
        builder.Services.AddSingleton<LeaseService>();
        builder.Services.AddSingleton<PackageStore>();
        builder.Services.AddSingleton<AccountStore>();
        builder.Services.AddSingleton<AuditLog>();
        builder.Services.AddSingleton<AccessTokens>();
        builder.Services.AddSingleton<ClientAssertions>();
        builder.Services.AddSingleton(OidcSettings.From(configuration));
        builder.Services.AddSingleton<OidcKeys>();
        builder.Services.AddSingleton<TrustedPublishing>();
        builder.Services.AddSingleton(FeedSettings.From(configuration));
        builder.Services.AddSingleton(FeedCredentialKeys.From(configuration));
        builder.Services.AddSingleton<FeedCredentialStore>();
        builder.Services.AddSingleton(services => new FeedCredentialCache(
            services.GetRequiredService<FeedCredentialStore>(),
            services.GetRequiredService<FeedCredentialKeys>(),
            services.GetRequiredService<ILogger<FeedCredentialCache>>(),
            TimeProvider.System));
        builder.Services.AddSingleton(services => new FeedFetcher(services.GetRequiredService<FeedSettings>(), services.GetRequiredService<FeedCredentialCache>()));
        builder.Services.AddSingleton(FeedWatcherSettings.From(configuration));
        builder.Services.AddSingleton<FeedStore>();
        builder.Services.AddSingleton<JobStore>();
        builder.Services.AddSingleton<FeedWatcher>();
        builder.Services.AddSingleton<FeedWorker>();
        builder.Services.AddHostedService(services => services.GetRequiredService<FeedWorker>());
        AddRateLimits(builder.Services, configuration);

        // Forwarded headers are only read from known proxies: addresses, or networks such as a container platform's
        // ingress (Azure Container Apps, Fly.io). Deploy keys limited to networks rely on the address.
        var knownProxies = Strings(configuration, "Versioneer:ForwardedHeaders:KnownProxies");
        var knownNetworks = Strings(configuration, "Versioneer:ForwardedHeaders:KnownNetworks");
        if (knownNetworks.FirstOrDefault(x => !System.Net.IPNetwork.TryParse(x, out _)) is { } badNetwork)
        {
            throw new InvalidOperationException($"Versioneer:ForwardedHeaders:KnownNetworks: '{badNetwork}' isn't a CIDR range, e.g. 10.0.0.0/8.");
        }

        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            foreach (var proxy in knownProxies)
            {
                options.KnownProxies.Add(IPAddress.Parse(proxy));
            }

            foreach (var network in knownNetworks)
            {
                options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
            }
        });

        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        if (knownProxies.Length > 0 || knownNetworks.Length > 0)
        {
            app.UseForwardedHeaders();
        }

        app.Use(AuthenticateAsync);
        app.UseRateLimiter();

        var info = new ServerInfo(
            "Versioneer",
            typeof(ServerApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown");
        app.MapGet("/health/live", () => Results.Ok()).DisableRateLimiting();
        app.MapGet("/health/ready", async (NpgsqlDataSource dataSource, CancellationToken cancellationToken) =>
        {
            try
            {
                await using var command = dataSource.CreateCommand("select 1");
                await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return Results.Ok();
            }
            catch (NpgsqlException)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        }).DisableRateLimiting();
        app.MapGet("/v1/info", () => info);
        app.MapOpenApi("/openapi/{documentName}.json").DisableRateLimiting();
        app.MapAuthEndpoints();
        app.MapVersionEndpoints();
        app.MapLeaseEndpoints();
        app.MapPackageEndpoints();
        app.MapFeedEndpoints();
        app.MapFeedCredentialEndpoints();
        app.MapAccountEndpoints();
        app.MapTrustEndpoints();
        return app;
    }

    /// <summary>
    /// Prepares the server: applies migrations unless <c>Versioneer:Database:MigrateOnStartup</c> is <c>false</c>, and
    /// loads the keys and the protected-names list so a misconfiguration fails at start-up. A database that can't be
    /// reached yet (it is still starting, or its host name doesn't resolve yet) is waited for, up to
    /// <c>Versioneer:Database:StartupTimeoutSeconds</c> (60); other database errors, such as a wrong password, fail at once.
    /// </summary>
    /// <param name="app">The application.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public static async Task InitializeAsync(WebApplication app, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(app);
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ServerApp));
        if (app.Services.GetRequiredService<SigningKeys>().IsEphemeral)
        {
            LogEphemeralKey(logger);
        }

        if (app.Services.GetRequiredService<AuthSettings>().AllowAnonymous)
        {
            LogAnonymous(logger);
        }

        _ = app.Services.GetRequiredService<ClientAssertions>();
        _ = app.Services.GetRequiredService<ProtectedNameList>();
        _ = app.Services.GetRequiredService<FeedFetcher>();
        if (app.Configuration.GetValue("Versioneer:Database:MigrateOnStartup", true))
        {
            var timeout = TimeSpan.FromSeconds(app.Configuration.GetValue("Versioneer:Database:StartupTimeoutSeconds", 60));
            var started = Stopwatch.StartNew();
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await MigrationRunner.MigrateAsync(app.Services.GetRequiredService<NpgsqlDataSource>(), cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (NpgsqlException exception) when (exception.IsTransient && started.Elapsed < timeout)
                {
                    LogWaitingForDatabase(logger, attempt, exception.Message);
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task AuthenticateAsync(HttpContext context, RequestDelegate next)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var caller = await context.RequestServices.GetRequiredService<AccessTokens>().ValidateAsync(header["Bearer ".Length..].Trim()).ConfigureAwait(false);
            if (caller == null)
            {
                context.Response.Headers.WWWAuthenticate = "Bearer error=\"invalid_token\"";
                await Problems.Create(StatusCodes.Status401Unauthorized, "InvalidToken", "The access token is invalid or has expired. Get a new one from /v1/auth/token.")
                    .ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            Caller.Set(context, caller);
        }
        else if (context.RequestServices.GetRequiredService<AuthSettings>().AllowAnonymous)
        {
            Caller.Set(context, Caller.Development);
        }

        await next(context).ConfigureAwait(false);
    }

    private static void AddRateLimits(IServiceCollection services, IConfiguration configuration)
    {
        // Per instance (plan §12.1): a looping client is slowed down, and the per-line allocation limit (§3.5) holds
        // across instances on its own.
        var perIdentity = configuration.GetValue("Versioneer:RateLimits:PerIdentityPerMinute", 1200);
        var perAddress = configuration.GetValue("Versioneer:RateLimits:PerAddressPerMinute", 300);
        services.AddRateLimiter(options =>
        {
            options.OnRejected = (context, _) => new ValueTask(
                Problems.Create(StatusCodes.Status429TooManyRequests, "RateLimited", "Too many requests. Retry in a minute.").ExecuteAsync(context.HttpContext));
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http =>
            {
                var caller = Caller.Of(http);
                return caller.IsAuthenticated
                    ? RateLimitPartition.GetFixedWindowLimiter("id:" + caller.Subject, _ => Window(perIdentity))
                    : RateLimitPartition.GetFixedWindowLimiter("ip:" + http.Connection.RemoteIpAddress, _ => Window(perAddress));
            });
        });

        static FixedWindowRateLimiterOptions Window(int permits) => new() { PermitLimit = permits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 };
    }

    private static ProtectedNameList LoadProtectedNames(ConfigurationManager configuration)
    {
        if (!configuration.GetValue("Versioneer:ProtectedNames:Enabled", true))
        {
            return ProtectedNameList.Empty;
        }

        var files = Strings(configuration, "Versioneer:ProtectedNames:Files");
        return ProtectedNamesLoader.Load(files is { Length: > 0 } ? files : [Path.Combine(AppContext.BaseDirectory, "protected-names.yaml")]);
    }

    private static string[] Strings(ConfigurationManager configuration, string key) =>
        [.. configuration.GetSection(key).GetChildren().Select(x => x.Value).OfType<string>().Where(x => x.Length > 0)];

    [LoggerMessage(Level = LogLevel.Warning, Message = "No Versioneer:Auth:SigningKey is set; using a key generated at start-up. Tokens won't survive a restart or work across instances (development only).")]
    private static partial void LogEphemeralKey(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The database can't be reached yet (attempt {Attempt}): {Reason} Retrying.")]
    private static partial void LogWaitingForDatabase(ILogger logger, int attempt, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Versioneer:Api:AllowAnonymous is on: every request without a token has full access. Development only.")]
    private static partial void LogAnonymous(ILogger logger);
}
