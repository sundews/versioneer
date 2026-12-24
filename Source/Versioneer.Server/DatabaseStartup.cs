// --------------------------------------------------------------------------------------------------------------------
// <copyright file="DatabaseStartup.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server;

using System;
using System.Data.Common;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Versioneer.Infrastructure;

/// <summary>
/// Prepares the database after the server has started, with <c>Versioneer:Database:StartFirst</c> (ADR 0027): until the
/// database answers and is migrated, however long that takes, requests wait a few seconds, which is enough when the
/// server only woke up, and then get 503 and are asked to come back. IIS needs this: it doesn't start a server again that gave up, but answers with an error until somebody recycles the site.
/// </summary>
internal sealed partial class DatabaseStartup
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RequestPatience = TimeSpan.FromSeconds(8);
    private readonly VersioneerDatabase database;
    private readonly bool migrate;
    private readonly ILogger<DatabaseStartup> logger;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool isWaiting;

    /// <summary>Initializes a new instance of the <see cref="DatabaseStartup"/> class.</summary>
    /// <param name="database">The database.</param>
    /// <param name="configuration">The configuration.</param>
    /// <param name="logger">The logger.</param>
    public DatabaseStartup(VersioneerDatabase database, IConfiguration configuration, ILogger<DatabaseStartup> logger)
    {
        this.database = database;
        this.migrate = configuration.GetValue("Versioneer:Database:MigrateOnStartup", true);
        this.logger = logger;
    }

    /// <summary>Starts to prepare the database once the server listens.</summary>
    /// <param name="lifetime">The server's lifetime.</param>
    public void RunAfterStart(IHostApplicationLifetime lifetime)
    {
        this.isWaiting = true;
        lifetime.ApplicationStarted.Register(() => _ = Task.Run(() => this.PrepareAsync(lifetime.ApplicationStopping)));
    }

    /// <summary>Answers 503 while the database isn't ready, except to requests that don't need it.</summary>
    /// <param name="context">The request.</param>
    /// <param name="next">The rest of the pipeline.</param>
    /// <returns>A task.</returns>
    public async Task AnswerAsync(HttpContext context, RequestDelegate next)
    {
        if (this.isWaiting && context.Request.Path.Value is not ("/health/live" or "/v1/info") && !await this.WaitAsync(context.RequestAborted).ConfigureAwait(false))
        {
            context.Response.Headers.RetryAfter = RetryInterval.TotalSeconds.ToString(CultureInfo.InvariantCulture);
            await Api.Problems.Create(StatusCodes.Status503ServiceUnavailable, "DatabaseUnavailable", "The server waits for its database. Try again in a moment.")
                .ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        await next(context).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The database isn't ready (attempt {Attempt}): {Reason} Requests get 503 until it is.")]
    private static partial void LogWaiting(ILogger logger, int attempt, string reason);

    private async Task<bool> WaitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await this.ready.Task.WaitAsync(RequestPatience, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            return false;
        }
    }

    private async Task PrepareAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (this.migrate)
                {
                    await MigrationRunner.MigrateAsync(this.database, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await this.database.PingAsync(cancellationToken).ConfigureAwait(false);
                }

                this.isWaiting = false;
                this.ready.SetResult();
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is DbException or InvalidOperationException or TimeoutException)
            {
                // Also an error that doesn't pass by itself, such as a wrong password: nobody would see the server end.
                LogWaiting(this.logger, attempt, exception.Message);
            }

            try
            {
                await Task.Delay(RetryInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
