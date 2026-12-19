// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PrepareCommand.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.Api;
using Versioneer.Client.Configuration;
using Versioneer.Client.Output;
using Versioneer.Client.Runs;
using Versioneer.Domain.Versioning;

/// <summary>
/// <c>vnr prepare</c> (ADR 0022): before the version analysis of a stable build, takes the package's lease, waits in
/// line until it holds it, finds the release base (the highest stable version on HEAD's history) while it holds it,
/// stores the base on the lease and starts the lease keeper. With a patch step above 1 it also tells whether the build is
/// a hotfix of the base, and stores that with it (ADR 0023); it looks for a hotfix on the stage's hotfix branches only,
/// unless <c>--hotfix</c> says otherwise. A prerelease build needs no lease: the lease is <c>none</c>; on a hotfix branch
/// it looks for a hotfix without a lease, so the outputs say what <c>vnr conclude</c> will preview, and otherwise it makes
/// no call to the server.
/// </summary>
internal static class PrepareCommand
{
    private static readonly Regex Duration = new(@"^\s*(?<Value>\d+(?:\.\d+)?)\s*(?<Unit>ms|s|m|h)?\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>Runs the command.</summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    /// <exception cref="FormatException">An option is invalid, or the clone can't show the release base.</exception>
    public static async Task<int> RunAsync(CommandContext context, PrepareOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.StageFile))
        {
            throw new FormatException("vnr prepare needs --stage-file, the file spt stage --stage-file wrote.");
        }

        var hold = ParseDuration(NextCommand.OptionValue(options.LeaseTime)) ?? Leases.DefaultHold;
        var hotfix = Hotfixes.Parse(options.Hotfix);
        var file = await StageFile.ReadAsync(context.FullPath(options.StageFile), options.StageFile, cancellationToken).ConfigureAwait(false);
        var run = CiRun.Detect(context.Environment);
        using var session = Session.Create(context, options.Server, run?.Ref);
        var configured = Configured(session.Config, file);
        var isStable = configured != null ? StageMatcher.Create(configured, file.Prefix, file.Postfix).IsStable : file.IsStable;
        if (isStable == null)
        {
            throw new FormatException($"The stage file '{options.StageFile}' has no isStable, and {VersioneerConfigReader.FileName} has no stage named like it.");
        }

        var package = options.Package ?? session.Config.Package;
        var stage = string.IsNullOrEmpty(file.Stage) ? file.Name : file.Stage;
        if (isStable == false)
        {
            session.Log($"Stage {file.Name} builds prereleases, which need no lease: lease {Leases.None}.");
            var preview = await Hotfixes.PrereleaseAsync(
                session,
                options.Package,
                token => NextCommand.CommitWithSourceAsync(session, options.Commit, token),
                hotfix,
                file.HotfixBranch,
                stage,
                NextCommand.OptionValue(options.TagPattern),
                cancellationToken).ConfigureAwait(false);
            Write(session, options, Leases.None, preview, file.Name, false, package);
            return 0;
        }

        package = session.Package(options.Package);
        var directory = context.WorkingDirectory;
        await ReleaseBase.RequireHistoryAsync(directory, cancellationToken).ConfigureAwait(false);
        var (commit, source) = await NextCommand.CommitWithSourceAsync(session, options.Commit, cancellationToken).ConfigureAwait(false);
        if (commit == null || await Git.ResolveCommitAsync(directory, commit, cancellationToken).ConfigureAwait(false) == null)
        {
            throw new FormatException($"The commit{(commit == null ? string.Empty : $" {commit}")} ({source}) isn't in this repository, so its release base can't be found.");
        }

        session.Log($"Stage {file.Name} builds a stable version of {package} from {ReleaseBase.Short(commit)} ({source}): taking the package's lease.");
        var lease = await Leases.TakeAsync(session, package, file.Name, commit, hold, cancellationToken).ConfigureAwait(false);
        try
        {
            var decided = Hotfixes.Decide(hotfix, file.HotfixBranch, stage, session);
            var found = await ReleaseBase.FindAsync(session, package, commit, NextCommand.OptionValue(options.TagPattern), decided == null ? lease.PatchStep : PatchSteps.Default, cancellationToken).ConfigureAwait(false);
            if (decided is { } chosen)
            {
                found = found with { Hotfix = chosen };
                if (hotfix is HotfixOption.True or HotfixOption.False)
                {
                    session.Log(chosen
                        ? $"--hotfix true: a hotfix of {found.Version ?? "(no release base)"}, without looking for releases on other histories."
                        : $"--hotfix false: an ordinary build from {found.Version ?? "(no release base)"}, without looking for releases on other histories.");
                }
            }
            else if (lease.PatchStep <= PatchSteps.Default)
            {
                session.Log($"{package} counts its patches in steps of 1, which leaves no room for hotfixes: an ordinary build.");
            }

            await session.RequireClient.SetLeaseBaseAsync(package, lease.Id, new LeaseBaseBody(found.Version, found.Commit, found.Hotfix), cancellationToken).ConfigureAwait(false);
            await LeaseKeeper.StartAsync(session, options.Server, package, lease, cancellationToken).ConfigureAwait(false);
            Write(session, options, lease.Id.ToString("D", CultureInfo.InvariantCulture), found, file.Name, true, package);
            return 0;
        }
        catch
        {
            await Leases.ReleaseAsync(session, package, lease.Id).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Parses a duration: a number with <c>ms</c>, <c>s</c>, <c>m</c> (the default) or <c>h</c>, or <c>hh:mm:ss</c>.</summary>
    /// <param name="value">The value, or <c>null</c>.</param>
    /// <returns>The duration, or <c>null</c> when there is none.</returns>
    /// <exception cref="FormatException">It isn't a positive duration.</exception>
    internal static TimeSpan? ParseDuration(string? value)
    {
        if (value == null)
        {
            return null;
        }

        TimeSpan duration;
        if (Duration.Match(value) is { Success: true } match)
        {
            var number = double.Parse(match.Groups["Value"].Value, CultureInfo.InvariantCulture);
            duration = match.Groups["Unit"].Value.ToLowerInvariant() switch
            {
                "ms" => TimeSpan.FromMilliseconds(number),
                "s" => TimeSpan.FromSeconds(number),
                "h" => TimeSpan.FromHours(number),
                _ => TimeSpan.FromMinutes(number),
            };
        }
        else if (!TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out duration))
        {
            throw new FormatException($"--lease-time '{value}' isn't a duration, e.g. 15m, 900s or 1h.");
        }

        return duration > TimeSpan.Zero ? duration : throw new FormatException($"--lease-time '{value}' must be longer than 0.");
    }

    private static StageConfig? Configured(VersioneerConfig config, StageFile file) =>
        (string.IsNullOrEmpty(file.VersionStage) ? null : config.Stages.FirstOrDefault(x => x.Name == file.VersionStage))
        ?? (string.IsNullOrEmpty(file.Stage) ? null : config.Stages.FirstOrDefault(x => x.Name == file.Stage));

    private static void Write(Session session, PrepareOptions options, string lease, ReleaseBase.Found? found, string stage, bool isStable, string? package)
    {
        var (ecosystem, name) = package == null ? (string.Empty, string.Empty) : VersioneerClient.ParsePackage(package);
        if (options.OutputFormats is { Count: > 0 } formats)
        {
            object?[] values =
            [
                lease,
                found?.Version ?? string.Empty,
                found?.Commit ?? string.Empty,
                found?.Source ?? string.Empty,
                found?.Hotfix == true ? "true" : "false",
                stage,
                isStable,
                package ?? string.Empty,
                name,
                ecosystem,
                "\"",
                Environment.NewLine,
            ];
            OutputFormats.Write(formats, options.OutputFile == null ? null : session.Context.FullPath(options.OutputFile), OutputFormats.PrepareNames, values, session.Context.Out);
        }
        else
        {
            session.Context.Out.WriteLine(lease);
        }
    }
}

/// <summary>The options of <c>vnr prepare</c>.</summary>
/// <param name="Server">The server options.</param>
/// <param name="StageFile">The stage file <c>spt stage</c> wrote.</param>
/// <param name="Package">The package.</param>
/// <param name="LeaseTime">How long to hold the lease once acquired, e.g. <c>15m</c>; the server caps it.</param>
/// <param name="Commit">The commit that is built; git's <c>HEAD</c> by default.</param>
/// <param name="TagPattern">The release tags' glob when no version with a commit is on the history, <c>v.*</c> by default.</param>
/// <param name="OutputFormats">spt-style output formats with <see cref="OutputFormats.PrepareNames"/>.</param>
/// <param name="OutputFile">The file for <c>&gt;|format</c>.</param>
/// <param name="Hotfix">
/// Blank (or <c>null</c>) looks for a hotfix on the stage's hotfix branches only; <c>auto</c> looks on any branch;
/// <c>true</c> or <c>false</c> decides without looking (ADR 0023).
/// </param>
internal sealed record PrepareOptions(
    ServerOptions Server,
    string? StageFile,
    string? Package = null,
    string? LeaseTime = null,
    string? Commit = null,
    string? TagPattern = null,
    IReadOnlyList<string>? OutputFormats = null,
    string? OutputFile = null,
    string? Hotfix = null);
