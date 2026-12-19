// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LeaseKeeper.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.Api;
using Versioneer.Client.Auth;

/// <summary>
/// The lease keeper (ADR 0022): <c>vnr lease keep</c>, which <c>vnr prepare</c> starts detached to renew the held lease
/// while the build runs between the prepare and conclude steps. It stops when the lease ends (410, 404), when the hold
/// time passes, or when renewals keep failing for longer than the lease's expiry, after which the lease lapsed anyway.
/// </summary>
internal static class LeaseKeeper
{
    /// <summary>How often the keeper renews the lease.</summary>
    public static readonly TimeSpan RenewInterval = TimeSpan.FromSeconds(15);

    /// <summary>How long renewals may fail before the keeper gives up: the server's default lease expiry.</summary>
    public static readonly TimeSpan FailureLimit = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Starts the keeper for a held lease. With a fixed OIDC token (<c>VERSIONEER_ID_TOKEN</c>), which the server
    /// exchanges only once (ADR 0014), the keeper gets <c>vnr prepare</c>'s access token in its environment
    /// (<c>VERSIONEER_TOKEN</c>, never on the command line); a fresh token source gives the keeper tokens of its own.
    /// </summary>
    /// <param name="session">The session of <c>vnr prepare</c>.</param>
    /// <param name="server">The server options <c>vnr prepare</c> got, passed on.</param>
    /// <param name="package">The package.</param>
    /// <param name="lease">The held lease.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The keeper's log file.</returns>
    public static async Task<string> StartAsync(Session session, ServerOptions server, string package, LeaseResponse lease, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(lease);
        var context = session.Context;
        var client = session.RequireClient;
        var folder = context.Environment("RUNNER_TEMP") is { Length: > 0 } runnerTemp ? runnerTemp : Path.GetTempPath();
        var log = Path.Combine(folder, $"vnr-lease-{lease.Id:D}.log");
        var until = lease.HoldUntil ?? DateTime.UtcNow + Leases.DefaultHold;
        var args = new List<string>
        {
            "lease",
            "keep",
            package,
            lease.Id.ToString("D", CultureInfo.InvariantCulture),
            "--until",
            until.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            "--log",
            log,
            "--server",
            client.Server.ToString(),
        };
        if (server.KeyId != null)
        {
            args.AddRange(["--key-id", server.KeyId]);
        }

        if (server.PrivateKey != null)
        {
            args.AddRange(["--private-key", context.FullPath(server.PrivateKey)]);
        }

        if (server.TimeoutSeconds is { } timeout)
        {
            args.AddRange(["--timeout", timeout.ToString(CultureInfo.InvariantCulture)]);
        }

        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        if (session.Credentials.IdToken is { IsFresh: false } idToken && await client.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false) is { } accessToken)
        {
            environment[Credentials.TokenVariable] = accessToken;
            var expires = client.AccessTokenExpiresAt;
            session.Log(expires is { } at && at < until
                ? $"vnr: warning: {idToken.Name} is a fixed OIDC token, which the server exchanges only once, so the lease keeper renews with this step's access token. It expires at {at.UtcDateTime.ToString("u", CultureInfo.InvariantCulture)}, before the hold time ends: the lease lapses about 2 minutes later unless vnr conclude ends it first. vnr conclude needs an OIDC token of its own."
                : $"{idToken.Name} is a fixed OIDC token, which the server exchanges only once, so the lease keeper renews with this step's access token. vnr conclude needs an OIDC token of its own.");
        }

        (context.StartKeeper ?? (x => StartProcess(x, context.WorkingDirectory)))(new KeeperStart(args, environment));
        session.Log($"Started the lease keeper; it renews the lease every {RenewInterval.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s and logs to {log}.");
        return log;
    }

    /// <summary>
    /// Starts <c>vnr</c> detached with the given arguments: the same executable (or, under the <c>dotnet</c> host, the
    /// same entry assembly), not waited on, with its environment and the keeper's variables. Its standard streams are
    /// the null device, and it inherits no other handle (<see cref="ProcessStartInfo.InheritedHandles"/>): on Windows,
    /// a child inherits every inheritable handle of its parent otherwise, among them the pipes the CI runner reads the
    /// step's output from, and the step wouldn't end before the keeper does.
    /// </summary>
    /// <param name="start">The arguments and the variables to set.</param>
    /// <param name="workingDirectory">The working directory.</param>
    /// <exception cref="InvalidOperationException">The executable isn't known.</exception>
    public static void StartProcess(KeeperStart start, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(start);
        var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("vnr's executable isn't known, so the lease keeper can't be started.");
        var arguments = new List<string>();

        // Under the dotnet host, the first command line argument is the entry assembly (vnr.dll).
        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            && Environment.GetCommandLineArgs() is [{ Length: > 0 } entryAssembly, ..])
        {
            arguments.Add(entryAssembly);
        }

        arguments.AddRange(start.Arguments);
        StartDetached(processPath, arguments, start.Environment, workingDirectory).Dispose();
    }

    /// <summary>Runs the keeper: <c>vnr lease keep</c>.</summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>0 when the lease ended or the hold time passed; 1 when renewals kept failing or another run owns the lease.</returns>
    /// <exception cref="FormatException">An option is invalid.</exception>
    public static async Task<int> RunAsync(CommandContext context, KeepOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        if (!Guid.TryParse(options.Lease, out var id))
        {
            throw new FormatException($"'{options.Lease}' isn't a lease ID.");
        }

        if (!DateTimeOffset.TryParse(options.Until, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var until))
        {
            throw new FormatException($"--until '{options.Until}' isn't a time.");
        }

        StreamWriter? logWriter = null;
        if (options.Log != null)
        {
            logWriter = new StreamWriter(new FileStream(context.FullPath(options.Log), FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
            context = new CommandContext
            {
                Out = logWriter,
                Error = logWriter,
                Environment = context.Environment,
                WorkingDirectory = context.WorkingDirectory,
                Handler = context.Handler,
                Delay = context.Delay,
            };
        }

        try
        {
            return await KeepAsync(context, options, id, until, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (logWriter != null)
            {
                await logWriter.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Starts a process detached (its own session or process group, no console), with the null device as its standard
    /// streams and no handle inherited from this process, and doesn't wait for it.
    /// </summary>
    /// <param name="fileName">The executable.</param>
    /// <param name="arguments">The arguments.</param>
    /// <param name="environment">The variables to set on top of this process' environment.</param>
    /// <param name="workingDirectory">The working directory.</param>
    /// <returns>The process.</returns>
    /// <exception cref="InvalidOperationException">The process didn't start.</exception>
    internal static Process StartDetached(string fileName, IEnumerable<string> arguments, IReadOnlyDictionary<string, string> environment, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(environment);
        using var nullDevice = File.OpenNullHandle();
        var start = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            StartDetached = true,
            StandardInputHandle = nullDevice,
            StandardOutputHandle = nullDevice,
            StandardErrorHandle = nullDevice,
            InheritedHandles = [],
            WorkingDirectory = workingDirectory,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        return Process.Start(start) ?? throw new InvalidOperationException($"{fileName} didn't start.");
    }

    private static async Task<int> KeepAsync(CommandContext context, KeepOptions options, Guid id, DateTimeOffset until, CancellationToken cancellationToken)
    {
        using var session = Session.Create(context, options.Server);
        var client = session.RequireClient;
        var lastSuccess = DateTimeOffset.UtcNow;
        session.Log($"{Now()} Keeping the lease {id} of {options.Package} until {until.UtcDateTime.ToString("u", CultureInfo.InvariantCulture)} at the latest.");
        while (true)
        {
            if (DateTimeOffset.UtcNow >= until)
            {
                session.Log($"{Now()} The hold time passed; the lease ends on the server.");
                return 0;
            }

            try
            {
                var lease = await client.RenewLeaseAsync(options.Package, id, cancellationToken).ConfigureAwait(false);
                lastSuccess = DateTimeOffset.UtcNow;
                if (lease.IsEnded)
                {
                    session.Log($"{Now()} The lease ended ({lease.EndReason}).");
                    return 0;
                }
            }
            catch (VersioneerApiException exception) when (exception.Status is 404 or 410)
            {
                session.Log($"{Now()} The lease ended: {exception.Message}");
                return 0;
            }
            catch (VersioneerApiException exception) when (exception.Status == 403)
            {
                session.Log($"{Now()} vnr: {exception.Code} ({exception.Status}): {exception.Message}");
                return 1;
            }
            catch (Exception exception) when (exception is VersioneerApiException or HttpRequestException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                if (DateTimeOffset.UtcNow - lastSuccess > FailureLimit)
                {
                    session.Log($"{Now()} Renewals failed for more than {FailureLimit.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s, so the lease lapsed: {exception.Message}");
                    return 1;
                }

                session.Log($"{Now()} vnr: warning: renewing failed: {exception.Message}");
            }

            await Leases.DelayAsync(session, RenewInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string Now() => DateTimeOffset.UtcNow.ToString("u", CultureInfo.InvariantCulture);
}

/// <summary>How <c>vnr prepare</c> starts the lease keeper.</summary>
/// <param name="Arguments">The arguments of <c>vnr</c>.</param>
/// <param name="Environment">The variables set for the keeper on top of the inherited environment, e.g. the access token.</param>
internal sealed record KeeperStart(IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment);

/// <summary>The options of <c>vnr lease keep</c>.</summary>
/// <param name="Server">The server options.</param>
/// <param name="Package">The package.</param>
/// <param name="Lease">The lease's ID.</param>
/// <param name="Until">When to stop at the latest, the lease's hold time (UTC, ISO 8601).</param>
/// <param name="Log">The log file, or <c>null</c> for standard error.</param>
internal sealed record KeepOptions(ServerOptions Server, string Package, string Lease, string? Until, string? Log);
