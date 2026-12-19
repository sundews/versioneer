// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Program.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Cli;

using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Sundew.Base;
using Sundew.CommandLine;
using Versioneer.Cli.Verbs;
using Versioneer.Client.Api;
using Versioneer.Client.Commands;
using Versioneer.Feeds;

/// <summary>Entry point of <c>vnr</c>, the universal Versioneer client (plan §10.2).</summary>
public static class Program
{
    /// <summary>Runs <c>vnr</c>.</summary>
    /// <param name="args">The command line arguments.</param>
    /// <returns>The exit code: 0 on success, 1 on an error, 2 when <c>latest</c> or <c>status</c> finds nothing.</returns>
    public static async Task<int> Main(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args is ["--version"])
        {
            Console.WriteLine(typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown");
            return 0;
        }

        // Ctrl-C and SIGTERM (a cancelled CI job) cancel the command, so vnr prepare and vnr conclude release the
        // package's lease before they exit (ADR 0022).
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, x =>
        {
            x.Cancel = true;
            cancellation.Cancel();
        });
        return await RunAsync(args, CommandContext.ForProcess(), cancellation.Token).ConfigureAwait(false);
    }

    /// <summary>Parses the arguments and runs the command.</summary>
    /// <param name="args">The arguments.</param>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    internal static async Task<int> RunAsync(string[] args, CommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        var parser = new CommandLineParser<int, string>();
        parser.AddVerb(new NextVersionVerb(), verb => RunAsync(context, () => NextCommand.RunAsync(context, verb.Options, cancellationToken)));
        parser.AddVerb(new PrepareVerb(), verb => RunAsync(context, () => PrepareCommand.RunAsync(context, verb.Options, cancellationToken)));
        parser.AddVerb(new ConcludeVerb(), verb => RunAsync(context, () => ConcludeCommand.RunAsync(context, verb.Options, cancellationToken)));
        parser.AddVerb(
            new LeaseVerbs(),
            _ => new ValueTask<R<int, ParserError<string>>>(R.Error(ParserError.From("lease needs a sub-command: keep."))),
            builder => builder.AddVerb(new LeaseKeepVerb(), verb => RunAsync(context, () => LeaseKeeper.RunAsync(context, verb.Options, cancellationToken))));
        parser.AddVerb(new RecordVerb(), verb => RunAsync(context, () => VersionCommands.RecordAsync(context, verb.Options, cancellationToken)));
        parser.AddVerb(new LatestVerb(), verb => RunAsync(context, () => VersionCommands.LatestAsync(context, verb.Options, cancellationToken)));
        parser.AddVerb(new StatusVerb(), verb => RunAsync(context, () => VersionCommands.StatusAsync(context, verb.Options, cancellationToken)));
        parser.AddVerb(new ImportVerb(), verb => RunAsync(context, () => ImportCommand.RunAsync(context, verb.Options, cancellationToken)));
        parser.AddVerb(
            new DeployKeyVerbs(),
            _ => new ValueTask<R<int, ParserError<string>>>(R.Error(ParserError.From("deploy-key needs a sub-command: generate, add, list or revoke."))),
            builder =>
            {
                builder.AddVerb(new GenerateKeyVerb(), verb => RunAsync(context, () => Task.FromResult(DeployKeyCommands.Generate(context, verb.Options))));
                builder.AddVerb(new AddKeyVerb(), verb => RunAsync(context, () => DeployKeyCommands.AddAsync(context, verb.Options, DateTimeOffset.UtcNow, cancellationToken)));
                builder.AddVerb(new ListKeysVerb(), verb => RunAsync(context, () => DeployKeyCommands.ListAsync(context, verb.Server, verb.Account, cancellationToken)));
                builder.AddVerb(new RevokeKeyVerb(), verb => RunAsync(context, () => DeployKeyCommands.RevokeAsync(context, verb.Server, verb.Account, verb.Id, cancellationToken)));
            });
        parser.AddVerb(
            new AccountVerbs(),
            _ => new ValueTask<R<int, ParserError<string>>>(R.Error(ParserError.From("account needs a sub-command: create or list."))),
            builder =>
            {
                builder.AddVerb(new CreateAccountVerb(), verb => RunAsync(context, () => AccountCommands.CreateAsync(context, verb.Server, verb.AccountName, verb.Kind, cancellationToken)));
                builder.AddVerb(new ListAccountsVerb(), verb => RunAsync(context, () => AccountCommands.ListAsync(context, verb.Server, cancellationToken)));
            });
        parser.AddVerb(
            new TrustVerbs(),
            _ => new ValueTask<R<int, ParserError<string>>>(R.Error(ParserError.From("trust needs a sub-command: apply, list or remove."))),
            builder =>
            {
                builder.AddVerb(new TrustApplyVerb(), verb => RunAsync(context, () => TrustCommands.ApplyAsync(context, verb.Options, cancellationToken)));
                builder.AddVerb(new TrustListVerb(), verb => RunAsync(context, () => TrustCommands.ListAsync(context, verb.Server, verb.Account, cancellationToken)));
                builder.AddVerb(new TrustRemoveVerb(), verb => RunAsync(context, () => TrustCommands.RemoveAsync(context, verb.Server, verb.Account, verb.PolicyName, cancellationToken)));
            });
        parser.AddVerb(
            new FeedVerbs(),
            _ => new ValueTask<R<int, ParserError<string>>>(R.Error(ParserError.From("feeds needs a sub-command: list, add, remove or sync."))),
            builder =>
            {
                builder.AddVerb(new FeedListVerb(), verb => RunAsync(context, () => FeedCommands.ListAsync(context, verb.Server, verb.Package, cancellationToken)));
                builder.AddVerb(new FeedAddVerb(), verb => RunAsync(context, () => FeedCommands.AddAsync(context, verb.Options, cancellationToken)));
                builder.AddVerb(new FeedRemoveVerb(), verb => RunAsync(context, () => FeedCommands.RemoveAsync(context, verb.Options, cancellationToken)));
                builder.AddVerb(new FeedSyncVerb(), verb => RunAsync(context, () => FeedCommands.SyncAsync(context, verb.Server, verb.Package, cancellationToken)));
            });
        parser.AddVerb(
            new FeedCredentialVerbs(),
            _ => new ValueTask<R<int, ParserError<string>>>(R.Error(ParserError.From("feed-credentials needs a sub-command: list, set or remove."))),
            builder =>
            {
                builder.AddVerb(new FeedCredentialListVerb(), verb => RunAsync(context, () => FeedCredentialCommands.ListAsync(context, verb.Server, cancellationToken)));
                builder.AddVerb(new FeedCredentialSetVerb(), verb => RunAsync(context, () => FeedCredentialCommands.SetAsync(context, verb.Options, cancellationToken)));
                builder.AddVerb(new FeedCredentialRemoveVerb(), verb => RunAsync(context, () => FeedCredentialCommands.RemoveAsync(context, verb.Server, verb.Id, cancellationToken)));
            });
        parser.AddVerb(new TokenVerb(), verb => RunAsync(context, () => DeployKeyCommands.TokenAsync(context, verb.Server, cancellationToken)));
        var result = await parser.ParseAsync(args).ConfigureAwait(false);
        if (result.IsSuccess)
        {
            return result.Value;
        }

        context.Error.WriteLine(result.Error.ToString());
        return 1;
    }

    private static async ValueTask<R<int, ParserError<string>>> RunAsync(CommandContext context, Func<Task<int>> command)
    {
        try
        {
            return R.Success(await command().ConfigureAwait(false));
        }
        catch (VersioneerApiException exception)
        {
            context.Error.WriteLine(exception.Status == 0 ? $"vnr: {exception.Message}" : $"vnr: {exception.Code} ({exception.Status}): {exception.Message}");
        }
        catch (Exception exception) when (exception is FormatException or IOException or UnauthorizedAccessException or FeedException)
        {
            context.Error.WriteLine($"vnr: {exception.Message}");
        }
        catch (OperationCanceledException)
        {
            context.Error.WriteLine("vnr: cancelled.");
        }

        return R.Success(1);
    }
}
