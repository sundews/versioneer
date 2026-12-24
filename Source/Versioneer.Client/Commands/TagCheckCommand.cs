// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TagCheckCommand.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Versioneer.Client.ReleaseStore;
using Versioneer.Client.Runs;

/// <summary>
/// <c>vnr tag check</c> (ADR 0024): finds release tags and pending markers that contradict each other or that
/// <c>vnr</c> ignores, local tags the remote doesn't have, and, with <c>--project</c>, SPP settings that differ from
/// <c>versioneer.yml</c>. It changes nothing.
/// </summary>
internal static class TagCheckCommand
{
    private const int NamedRefs = 5;

    private static readonly string[] SppProperties = ["SppPatchStep", "SppReleaseTagFormat", "SppReleaseMarkerPrefix"];

    /// <summary>Runs the command.</summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code: 1 when there is an error, 0 with only warnings or nothing.</returns>
    /// <exception cref="FormatException">An option is invalid, or the project can't be evaluated.</exception>
    /// <exception cref="ReleaseStoreException">git failed.</exception>
    public static async Task<int> RunAsync(CommandContext context, TagCheckOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        using var session = Session.Create(context, options.Server);
        var releases = LocalReleases.Create(session, options.TagPattern, options.Remote);
        var naming = releases.Naming;
        var refs = await releases.Store.InspectAsync(ReleaseSource.Remote, cancellationToken).ConfigureAwait(false);
        var local = await releases.Store.LocalRefsAsync(cancellationToken).ConfigureAwait(false);
        List<Finding> findings = [.. CheckRefs(refs, naming, TagCommands.OptionsText(options)), .. CheckLocal(refs, local, naming, TagCommands.OptionsText(options))];
        if (Builds.OptionValue(options.Project) is { } project)
        {
            var properties = await ReadPropertiesAsync(context, context.FullPath(project), cancellationToken).ConfigureAwait(false);
            findings.AddRange(CheckSpp(properties, naming, session.Config.PatchStep));
        }

        foreach (var finding in findings.OrderBy(x => x.IsError ? 0 : 1))
        {
            context.Out.WriteLine($"{(finding.IsError ? "error" : "warning")}: {finding.Message}");
        }

        var errors = findings.Count(x => x.IsError);
        var tags = refs.Count(x => x.Kind == ReleaseRefKind.Release);
        session.Log($"Checked {TagCommands.Plural(tags, "tag")} and {TagCommands.Plural(refs.Count - tags, "pending marker")} matching {naming.TagPattern} on {naming.RemoteName}: {TagCommands.Plural(errors, "error")}, {TagCommands.Plural(findings.Count - errors, "warning")}.");
        return errors > 0 ? 1 : 0;
    }

    /// <summary>Compares SPP's settings with the naming and the patch step.</summary>
    /// <param name="properties">The properties by name.</param>
    /// <param name="naming">The naming.</param>
    /// <param name="patchStep">The patch step in <c>versioneer.yml</c>.</param>
    /// <returns>The findings.</returns>
    internal static IEnumerable<Finding> CheckSpp(IReadOnlyDictionary<string, string> properties, ReleaseNaming naming, int patchStep)
    {
        string Value(string name) => properties.GetValueOrDefault(name)?.Trim() ?? string.Empty;
        var step = Value("SppPatchStep");
        var format = Value("SppReleaseTagFormat");
        var markerPrefix = Value("SppReleaseMarkerPrefix");
        if (step.Length == 0 && format.Length == 0 && markerPrefix.Length == 0)
        {
            yield return new Finding(true, "The project has no SPP settings: does it use Sundew.Packaging.Publish, and is it restored?");
            yield break;
        }

        var expectedStep = patchStep.ToString(CultureInfo.InvariantCulture);
        if (step.Length > 0 && step != expectedStep)
        {
            yield return new Finding(true, $"SppPatchStep is {step}, but patchStep in versioneer.yml is {expectedStep}: local builds and the pipeline count patches differently.");
        }

        if (format.Length == 0)
        {
            yield return new Finding(false, "SppReleaseTagFormat isn't set, so local builds don't read the release tags and markers.");
            yield break;
        }

        var expectedFormat = naming.TagPrefix + "{Version}";
        if (format != expectedFormat)
        {
            yield return new Finding(true, $"SppReleaseTagFormat is {format}, but the release tags are {naming.TagPattern}: it should be {expectedFormat}.");
        }

        if (markerPrefix.Length > 0 && markerPrefix != naming.MarkerPrefix)
        {
            yield return new Finding(true, $"SppReleaseMarkerPrefix is {markerPrefix}, but the pending markers are under {naming.MarkerPrefix}.");
        }
    }

    private static IEnumerable<Finding> CheckRefs(IReadOnlyList<StoredRef> refs, ReleaseNaming naming, string options)
    {
        foreach (var group in refs.Where(x => x.IsTaken).GroupBy(x => x.Version!, VersionComparer.Version).OrderByDescending(x => x.Key, VersionComparer.Version))
        {
            var version = group.Key.ToNormalizedString();
            if (group.Select(x => x.Commit).Distinct(StringComparer.Ordinal).Count() > 1)
            {
                yield return new Finding(true, $"{version} is at more than one commit: {string.Join(", ", group.Select(x => $"{TagCommands.Shorten(x.RefName)} at {ReleaseBase.Short(x.Commit!)}"))}. Keep the one that was published.");
            }
            else if (group.Any(x => x.Kind == ReleaseRefKind.Release) && group.FirstOrDefault(x => x.Kind == ReleaseRefKind.Pending) is { } leftover)
            {
                yield return new Finding(false, $"{leftover.RefName} is left beside the release tag of {version}: vnr tag prune --apply{options} deletes it.");
            }
        }

        if (Named(refs.Where(x => x.Version is { IsPrerelease: false } && x.Commit == null)) is { } noCommit)
        {
            yield return new Finding(true, $"Not at a commit, so the version doesn't count: {noCommit}.");
        }

        if (Named(refs.Where(x => x.Version == null)) is { } noVersion)
        {
            yield return new Finding(false, $"No version after {naming.TagPrefix}, so vnr ignores it: {noVersion}.");
        }

        if (Named(refs.Where(x => x.Version is { IsPrerelease: true })) is { } prereleases)
        {
            yield return new Finding(false, $"A prerelease, which vnr ignores, since only stable versions have release tags: {prereleases}.");
        }

        if (Named(refs.Where(x => x.IsTaken && x.RefName != (x.Kind == ReleaseRefKind.Release ? naming.TagRef(x.Version!) : naming.MarkerRef(x.Version!)))) is { } spelled)
        {
            yield return new Finding(false, $"Not spelled as vnr and SPP name the version (1.3.1.0 is {naming.TagPrefix}1.3.1); it counts, but looking the tag up by version misses it: {spelled}.");
        }

        if (Named(refs.Where(x => x is { Kind: ReleaseRefKind.Release, IsTaken: true, ObjectType: "commit" })) is { } lightweight)
        {
            yield return new Finding(false, $"Lightweight release tag, which doesn't say when or by which run it was released: {lightweight}.");
        }

        if (Named(refs.Where(x => x is { Kind: ReleaseRefKind.Pending, IsTaken: true } && x.Trailers?.Run == null)) is { } noRun)
        {
            yield return new Finding(false, $"Pending marker without a {MarkerTrailers.RunKey} trailer, so no re-run can reuse it: {noRun}.");
        }
    }

    private static IEnumerable<Finding> CheckLocal(IReadOnlyList<StoredRef> refs, IReadOnlyDictionary<string, string> local, ReleaseNaming naming, string options)
    {
        var remote = refs.ToDictionary(x => x.RefName, x => x.ObjectId, StringComparer.Ordinal);
        var tags = local.Where(x => naming.IsInPattern(x.Key) && x.Key.StartsWith(ReleaseNaming.TagsNamespace, StringComparison.Ordinal)).ToList();
        var markers = local.Where(x => naming.IsInPattern(x.Key) && !x.Key.StartsWith(ReleaseNaming.TagsNamespace, StringComparison.Ordinal)).ToList();
        if (Named(tags.Where(x => !remote.ContainsKey(x.Key)).Select(x => x.Key)) is { } unpushed)
        {
            yield return new Finding(false, $"Only in this clone, not on {naming.RemoteName} (vnr tag create <version> --commit <tag>{options} creates it there, vnr tag fetch{options} deletes it here): {unpushed}.");
        }

        if (Named(tags.Where(x => remote.TryGetValue(x.Key, out var objectId) && objectId != x.Value).Select(x => x.Key)) is { } moved)
        {
            yield return new Finding(false, $"This clone's tag isn't the one on {naming.RemoteName} (vnr tag fetch{options} replaces it): {moved}.");
        }

        if (Named(markers.Where(x => !remote.TryGetValue(x.Key, out var objectId) || objectId != x.Value).Select(x => x.Key)) is { } stale)
        {
            yield return new Finding(false, $"Stale pending marker in this clone (vnr tag fetch{options} updates it): {stale}.");
        }
    }

    private static string? Named(IEnumerable<StoredRef> refs) => Named(refs.Select(x => x.RefName));

    private static string? Named(IEnumerable<string> refNames)
    {
        var names = refNames.Select(TagCommands.Shorten).ToList();
        return names.Count == 0
            ? null
            : string.Join(", ", names.Take(NamedRefs)) + (names.Count > NamedRefs ? $" and {(names.Count - NamedRefs).ToString(CultureInfo.InvariantCulture)} more" : string.Empty);
    }

    private static async Task<IReadOnlyDictionary<string, string>> ReadPropertiesAsync(CommandContext context, string project, CancellationToken cancellationToken)
    {
        if (!File.Exists(project))
        {
            throw new FormatException($"--project '{project}' doesn't exist.");
        }

        var (exitCode, output, error) = await Processes.RunAsync("dotnet", context.WorkingDirectory, null, null, cancellationToken, "msbuild", project, "-nologo", "-nodeReuse:false", $"-getProperty:{string.Join(',', SppProperties)}").ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new FormatException($"--project: MSBuild couldn't evaluate {project}: {(error.Trim().Length > 0 ? error.Trim() : output.Trim())}");
        }

        try
        {
            using var document = JsonDocument.Parse(output);
            var values = document.RootElement.GetProperty("Properties");
            return SppProperties.ToDictionary(x => x, x => values.TryGetProperty(x, out var value) ? value.GetString() ?? string.Empty : string.Empty, StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new FormatException($"--project: MSBuild's answer for {project} can't be read (it needs the .NET SDK 8 or later): {output.Trim()}", exception);
        }
    }

    /// <summary>What the check found.</summary>
    /// <param name="IsError">Whether it is an error, which makes the exit code 1.</param>
    /// <param name="Message">The message.</param>
    internal sealed record Finding(bool IsError, string Message);
}

/// <summary>The options of <c>vnr tag check</c>.</summary>
/// <param name="Server">The server options.</param>
/// <param name="Remote">The remote.</param>
/// <param name="TagPattern">The tag pattern.</param>
/// <param name="Project">A project whose SPP settings are compared with <c>versioneer.yml</c>, or blank.</param>
internal sealed record TagCheckOptions(ServerOptions Server, string? Remote = null, string? TagPattern = null, string? Project = null) : TagOptions(Server, Remote, TagPattern);
