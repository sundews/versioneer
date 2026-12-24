// --------------------------------------------------------------------------------------------------------------------
// <copyright file="StageResolver.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.Configuration;
using Versioneer.Client.Runs;

/// <summary>
/// The stage of a build, resolved the same way by <c>vnr prepare</c> and <c>vnr conclude</c> (ADR 0019, ADR 0024): from
/// the stage file <c>spt stage --stage-file</c> wrote, or from the git ref matched against the stages in
/// <c>versioneer.yml</c> (<c>--ref</c>, else the CI system's, else git's), or a stage named with <c>--stage</c>. The stage
/// file excludes <c>--ref</c> and <c>--stage</c>; without any of them, the ref is matched.
/// </summary>
internal static class StageResolver
{
    /// <summary>
    /// Reads where the stage comes from: the stage file, or the stage and ref options. CI templates expand an unset
    /// input to an empty string, so a blank <c>--stage</c> or <c>--ref</c> is none; a blank <c>--stage-file</c> is an
    /// error, since it usually means spt didn't write the file.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="stageFile">The <c>--stage-file</c> option.</param>
    /// <param name="stage">The <c>--stage</c> option.</param>
    /// <param name="gitRef">The <c>--ref</c> option.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Where the stage comes from, and the git ref of the build.</returns>
    /// <exception cref="FormatException">The options are combined wrongly, or the stage file can't be used.</exception>
    public static async Task<StageSource> ReadAsync(CommandContext context, string? stageFile, string? stage, string? gitRef, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var stageOption = Builds.OptionValue(stage);
        var refOption = Builds.OptionValue(gitRef);
        StageFile? file = null;
        if (stageFile != null)
        {
            if (string.IsNullOrWhiteSpace(stageFile))
            {
                throw new FormatException("--stage-file needs the path of the file spt stage --stage-file wrote.");
            }

            if (stageOption != null || refOption != null)
            {
                throw new FormatException($"--stage-file can't be combined with {(stageOption != null ? "--stage" : "--ref")}: the stage file already holds the stage spt matched. Give either --stage-file, or --ref and --stage.");
            }

            file = await StageFile.ReadAsync(context.FullPath(stageFile), stageFile, cancellationToken).ConfigureAwait(false);
        }

        var resolvedRef = refOption
            ?? CiRun.Detect(context.Environment)?.Ref
            ?? await Git.CurrentRefAsync(context.WorkingDirectory, cancellationToken).ConfigureAwait(false);
        return new StageSource(file, stageFile, stageOption, resolvedRef);
    }

    /// <summary>
    /// Resolves the stage. From a stage file: the configured stage named like the file's version stage, else its stage,
    /// with the file's prefix and postfix where the stage sets none (its regex isn't used); the built-in stage
    /// <c>none</c>; else a stage of its own, stable or a prerelease as spt decided. From the options: the stage named
    /// with <c>--stage</c> (a configured one, which still takes its prefix and postfix from its regex when the ref
    /// matches it; the built-in <c>none</c>; else a stage of its own, stable unless a prerelease format is given), else
    /// the first configured stage whose regex matches the ref.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="source">Where the stage comes from.</param>
    /// <param name="overrides">
    /// The overrides of <c>vnr conclude</c>, which numbers the build, so a prerelease stage needs a prerelease format;
    /// <c>null</c> for <c>vnr prepare</c>, which only needs to know whether the stage is stable.
    /// </param>
    /// <returns>The stage.</returns>
    /// <exception cref="FormatException">The stage can't be resolved.</exception>
    public static StageMatch Resolve(Session session, StageSource source, StageOverrides? overrides)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(source);
        var stage = source.File is { } file
            ? FromFile(session, file, source.FilePath, overrides)
            : FromOptions(session.Config, source.Stage, source.Ref, overrides?.PrereleaseFormat);
        return overrides == null ? stage : Overridden(stage, overrides);
    }

    /// <summary>Gets a value indicating whether a stage is the built-in <c>none</c>: no stage named <c>none</c> is configured.</summary>
    /// <param name="config">The configuration.</param>
    /// <param name="stage">The stage.</param>
    /// <returns><c>true</c> for the built-in stage <c>none</c>.</returns>
    public static bool IsBuiltInNone(VersioneerConfig config, StageMatch stage)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(stage);
        return !stage.IsStable
            && string.Equals(stage.Name, StageMatcher.NoneStage, StringComparison.Ordinal)
            && !config.Stages.Any(x => string.Equals(x.Name, StageMatcher.NoneStage, StringComparison.Ordinal));
    }

    private static StageMatch FromFile(Session session, StageFile file, string? path, StageOverrides? overrides)
    {
        var stages = session.Config.Stages;
        var configured = (string.IsNullOrEmpty(file.VersionStage) ? null : stages.FirstOrDefault(x => x.Name == file.VersionStage))
            ?? (string.IsNullOrEmpty(file.Stage) ? null : stages.FirstOrDefault(x => x.Name == file.Stage));
        if (configured != null)
        {
            var stage = StageMatcher.Create(configured, file.Prefix, file.Postfix, file.HotfixBranch);
            session.Log($"Stage: {stage.Name}, from the stage file and {VersioneerConfigReader.FileName}.");
            if (file.IsStable is { } isStable && isStable != stage.IsStable)
            {
                session.Log($"spt selected {Describe(file)} as {(isStable ? "a stable stage" : "a prerelease stage")}, but {stage.Name} in {VersioneerConfigReader.FileName} is {(stage.IsStable ? "stable" : "a prerelease")}; {VersioneerConfigReader.FileName} wins.");
            }

            return stage;
        }

        if (string.Equals(file.Name, StageMatcher.NoneStage, StringComparison.Ordinal))
        {
            if (file.IsStable == true)
            {
                session.Log($"vnr: warning: the stage file says {StageMatcher.NoneStage} is stable, but the built-in stage {StageMatcher.NoneStage} builds prereleases; add a stage named {StageMatcher.NoneStage} to {VersioneerConfigReader.FileName} to change that.");
            }

            session.Log($"Stage: {StageMatcher.NoneStage} (built-in).");
            return StageMatcher.None(file.Prefix, file.Postfix, file.HotfixBranch);
        }

        // --prerelease-format makes the stage a prerelease anyway, so isStable only matters without it.
        var prereleaseFormat = overrides?.PrereleaseFormat;
        if (prereleaseFormat == null)
        {
            var names = string.Join(" or ", new[] { file.VersionStage, file.Stage }.Where(x => !string.IsNullOrEmpty(x)).Distinct(StringComparer.Ordinal).Select(x => $"'{x}'"));
            if (file.IsStable == null)
            {
                throw new FormatException($"The stage file '{path}' has no isStable, and {VersioneerConfigReader.FileName} has no stage named {names}.");
            }

            if (file.IsStable == false && overrides != null)
            {
                throw new FormatException($"The stage '{file.Name}' from the stage file builds a prerelease, but {VersioneerConfigReader.FileName} has no stage named {names} to take its prerelease format from. Add the stage with a prerelease format to {VersioneerConfigReader.FileName}, or use --prerelease-format.");
            }
        }

        var isStableStage = prereleaseFormat == null && file.IsStable == true;
        var kind = prereleaseFormat != null ? "a prerelease, from --prerelease-format" : isStableStage ? "stable" : "a prerelease";
        session.Log($"Stage: {file.Name}, from the stage file ({kind}; not in {VersioneerConfigReader.FileName}).");
        return new StageMatch(file.Name, isStableStage, null, StageMatcher.Sanitize(file.Prefix), StageMatcher.Sanitize(file.Postfix), null, null, file.HotfixBranch);
    }

    private static StageMatch FromOptions(VersioneerConfig config, string? stageName, string? gitRef, string? prereleaseFormat)
    {
        if (stageName != null)
        {
            var configured = config.Stages.FirstOrDefault(x => x.Name == stageName);

            // A chosen stage still takes Prefix and Postfix from its regex when the ref matches it.
            return configured != null
                ? StageMatcher.Match([configured], gitRef) ?? StageMatcher.Match([configured with { Match = null }], gitRef)!
                : string.Equals(stageName, StageMatcher.NoneStage, StringComparison.Ordinal)
                    ? StageMatcher.None(null, null, false)
                    : new StageMatch(stageName, prereleaseFormat == null, null, null, null, null, null);
        }

        if (config.Stages.Count == 0)
        {
            throw new FormatException($"No stages: add stages to {VersioneerConfigReader.FileName}, or use --stage or --stage-file.");
        }

        return StageMatcher.Match(config.Stages, gitRef)
            ?? throw new FormatException(gitRef == null
                ? "The git ref is unknown, so no stage matches. Use --ref, --stage or --stage-file."
                : $"No stage matches '{gitRef}'. Stages: {string.Join(", ", config.Stages.Select(x => x.Name))}. Add a stage without 'match' as a fallback, or use --stage or --stage-file.");
    }

    private static string Describe(StageFile file)
    {
        if (string.IsNullOrEmpty(file.Stage))
        {
            return file.VersionStage!;
        }

        return string.IsNullOrEmpty(file.VersionStage) || file.VersionStage == file.Stage ? file.Stage : $"{file.Stage} ({file.VersionStage})";
    }

    private static StageMatch Overridden(StageMatch stage, StageOverrides overrides) =>
        stage with
        {
            IsStable = overrides.PrereleaseFormat != null ? false : stage.IsStable,
            PrereleaseFormat = overrides.PrereleaseFormat ?? stage.PrereleaseFormat,
            Prefix = StageMatcher.Sanitize(overrides.Prefix) ?? stage.Prefix,
            Postfix = StageMatcher.Sanitize(overrides.Postfix) ?? stage.Postfix,
            Metadata = overrides.Metadata ?? stage.Metadata,
            MetadataFormat = overrides.MetadataFormat ?? stage.MetadataFormat,
        };
}

/// <summary>Where the stage of a build comes from.</summary>
/// <param name="File">The stage file, or <c>null</c> when the stage comes from the options.</param>
/// <param name="FilePath">The <c>--stage-file</c> option as given, for messages.</param>
/// <param name="Stage">The <c>--stage</c> option, or <c>null</c> to match the ref.</param>
/// <param name="Ref">The git ref: <c>--ref</c>, else the CI system's, else git's; <c>null</c> when unknown.</param>
internal sealed record StageSource(StageFile? File, string? FilePath, string? Stage, string? Ref);

/// <summary>What <c>vnr conclude</c> sets on the stage.</summary>
/// <param name="PrereleaseFormat">The prerelease format; makes the stage a prerelease.</param>
/// <param name="Prefix">The prerelease prefix.</param>
/// <param name="Postfix">The prerelease postfix.</param>
/// <param name="Metadata">The build metadata.</param>
/// <param name="MetadataFormat">The metadata format.</param>
internal sealed record StageOverrides(string? PrereleaseFormat = null, string? Prefix = null, string? Postfix = null, string? Metadata = null, string? MetadataFormat = null);
