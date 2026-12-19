// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersionCommands.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.Api;
using Versioneer.Client.Output;
using Versioneer.Domain.Versioning;

/// <summary><c>vnr record</c>, <c>vnr latest</c> and <c>vnr status</c>.</summary>
internal static class VersionCommands
{
    /// <summary>The exit code when there is nothing to show.</summary>
    public const int NotFound = 2;

    /// <summary>The problem code of a version Versioneer has never seen (ADR 0017).</summary>
    public const string VersionNotFound = "VersionNotFound";

    /// <summary>
    /// Records a version the client chose (SPP's <c>forceVersion</c>, or <c>-p:Version=</c> during an outage), so the
    /// counter counts it (plan §3.2, §11).
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> RecordAsync(CommandContext context, RecordOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        using var session = Session.Create(context, options.Server);
        var package = session.Package(options.Package);
        var scheme = options.Scheme ?? session.Config.Scheme;
        if (scheme != null && !VersioningScheme.TryParse(scheme, out _, out var schemeError))
        {
            throw new FormatException(schemeError);
        }

        // The commit makes the version the release base of every build whose history contains it (ADR 0022), so say
        // which one is sent; outside CI, git's HEAD may be a later commit than the one the version was built from.
        var (commit, source) = await NextCommand.CommitWithSourceAsync(session, options.Commit, cancellationToken).ConfigureAwait(false);
        if (commit == null)
        {
            session.Log($"Recording {options.Version} without a commit: it can't be a release base until a version with a commit follows it. Pass --commit with the commit it was built from.");
        }
        else if (NextCommand.OptionValue(options.Commit) == null && session.Run == null)
        {
            session.Log($"vnr: warning: recording {options.Version} with {source} {commit} as its commit, the release base of every build whose history contains it. Pass --commit with the commit it was built from if that is another one.");
        }
        else
        {
            session.Log($"Recording {options.Version} with the commit {commit}, from {source}.");
        }

        // A stable version recorded without a lease waits while another run holds the package's lease (ADR 0022).
        var result = await Leases.RetryWhileHeldAsync(
            session,
            package,
            () => session.RequireClient.RecordAsync(
                package,
                new RecordVersionBody(options.Version, scheme, options.Metadata, options.Stage, NextCommand.AnonymousRunIdentity(session), commit),
                cancellationToken),
            cancellationToken).ConfigureAwait(false);
        session.Log($"{package} {result.FullVersion} recorded (line {result.Line}, {result.Scheme}{(result.Reused ? ", reused by this run" : string.Empty)}).");
        var (ecosystem, name) = VersioneerClient.ParsePackage(package);
        NextCommand.Finish(
            session,
            options.Write,
            options.OutputFormats,
            options.OutputFile,
            new VersionOutput(ecosystem, name, result.Version, result.FullVersion, options.Stage, true, result.Line, result.Scheme, "none", result.Allocated, result.Reused, result.LineMoved));
        return 0;
    }

    /// <summary>Prints the latest version, or exits with <see cref="NotFound"/>.</summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> LatestAsync(CommandContext context, LatestOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        using var session = Session.Create(context, options.Server);
        var package = session.Package(options.Package);
        var latest = await session.RequireClient.LatestAsync(package, options.Line, options.Prerelease, options.Seen, cancellationToken).ConfigureAwait(false);
        if (latest == null)
        {
            session.Log($"{package} has no {(options.Prerelease ? string.Empty : "stable ")}version{(options.Line == null ? string.Empty : $" in line {options.Line}")} yet.");
            return NotFound;
        }

        context.Out.WriteLine(latest);
        return 0;
    }

    /// <summary>
    /// Shows one version's status (<c>allocated</c>, <c>seen</c>, <c>gap</c>, <c>unknown</c> or <c>observed</c>), or exits
    /// with <see cref="NotFound"/> for a version Versioneer has never seen; or the package's settings and recent versions.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> StatusAsync(CommandContext context, StatusOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        using var session = Session.Create(context, options.Server);
        var package = session.Package(options.Package);
        var client = session.RequireClient;
        var output = context.Out;
        if (options.Version != null)
        {
            VersionLookup lookup;
            try
            {
                lookup = await client.GetVersionAsync(package, options.Version, cancellationToken).ConfigureAwait(false);
            }
            catch (VersioneerApiException exception) when (exception.Code == VersionNotFound)
            {
                // Never allocated nor seen on a feed (ADR 0017); "unknown" is a status: on no feed that could be read.
                output.WriteLine($"{package} {options.Version}: not found (never allocated, imported or seen on a feed)");
                return NotFound;
            }

            output.WriteLine($"{package} {lookup.Version}: {lookup.Status}");
            if (lookup.Allocation is { } allocation)
            {
                output.WriteLine($"  allocated {Time(allocation.CreatedAt)} for {allocation.Stage} in line {allocation.Line}{(allocation.Bump is "none" or "" ? string.Empty : $", bump {allocation.Bump}")}{(allocation.Actor == null ? string.Empty : $", by {allocation.Actor}")}");
            }

            foreach (var feed in lookup.Feeds)
            {
                output.WriteLine($"  seen on {feed}");
            }

            return 0;
        }

        var info = await client.GetPackageAsync(package, cancellationToken).ConfigureAwait(false);
        output.WriteLine($"{info.Ecosystem}/{info.Name}");
        output.WriteLine($"  scheme: {info.Scheme ?? "(none yet)"}{(info.Bumps.Count == 0 ? string.Empty : $", bumps: {string.Join(", ", info.Bumps)}")}");
        output.WriteLine($"  current line: {info.CurrentLine ?? "(none yet)"}");
        output.WriteLine($"  account: {info.Account ?? "(none)"}{(info.IsPrivate ? ", private" : string.Empty)}");
        var page = await client.ListVersionsAsync(package, options.Count, cancellationToken).ConfigureAwait(false);
        if (page.Items.Count == 0)
        {
            output.WriteLine("  no allocations yet");
            return 0;
        }

        output.WriteLine("  recent versions:");
        foreach (var item in page.Items)
        {
            output.WriteLine($"    {item.FullVersion,-28} {item.Status,-10} {item.Stage,-12} {Time(item.CreatedAt)}{(item.Bump is "none" or "" ? string.Empty : $" bump {item.Bump}")}");
        }

        return 0;
    }

    private static string Time(DateTime value) => value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}

/// <summary>The options of <c>vnr record</c>.</summary>
/// <param name="Server">The server options.</param>
/// <param name="Version">The version to record.</param>
/// <param name="Package">The package.</param>
/// <param name="Scheme">The scheme.</param>
/// <param name="Stage">The stage, for the history.</param>
/// <param name="Metadata">Build metadata to add.</param>
/// <param name="Write">Manifests to write the version into.</param>
/// <param name="OutputFormats">spt-compatible output formats.</param>
/// <param name="OutputFile">The file for <c>&gt;|format</c>.</param>
/// <param name="Commit">The commit the version is built from (ADR 0021); git's <c>HEAD</c>, else the CI's commit, by default.</param>
internal sealed record RecordOptions(
    ServerOptions Server,
    string Version,
    string? Package = null,
    string? Scheme = null,
    string? Stage = null,
    string? Metadata = null,
    IReadOnlyList<string>? Write = null,
    IReadOnlyList<string>? OutputFormats = null,
    string? OutputFile = null,
    string? Commit = null);

/// <summary>The options of <c>vnr latest</c>.</summary>
/// <param name="Server">The server options.</param>
/// <param name="Package">The package.</param>
/// <param name="Line">The line, or <c>null</c> for the whole package.</param>
/// <param name="Prerelease">Whether prereleases count.</param>
/// <param name="Seen">Whether only versions seen on a feed count.</param>
internal sealed record LatestOptions(ServerOptions Server, string? Package = null, string? Line = null, bool Prerelease = false, bool Seen = false);

/// <summary>The options of <c>vnr status</c>.</summary>
/// <param name="Server">The server options.</param>
/// <param name="Version">A version to look up, or <c>null</c> for the package.</param>
/// <param name="Package">The package.</param>
/// <param name="Count">How many recent versions to list.</param>
internal sealed record StatusOptions(ServerOptions Server, string? Version = null, string? Package = null, int Count = 10);
