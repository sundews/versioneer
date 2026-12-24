// --------------------------------------------------------------------------------------------------------------------
// <copyright file="StageMatcher.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Runs;

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Versioneer.Client.Configuration;

/// <summary>
/// Matches the git ref against the stages in order, like spt: the first stage whose regex matches anywhere in the ref
/// wins, and a stage without a regex matches any ref. The regex's <c>Prefix</c> and <c>Postfix</c> groups fill in the
/// prerelease prefix and postfix, and its <c>Hotfix</c> group marks the stage's hotfix branches (ADR 0023): when it took
/// part in the match, even with an empty capture, the build is on a hotfix branch.
/// </summary>
internal static class StageMatcher
{
    /// <summary>
    /// The name of the built-in stage <c>none</c>: a prerelease, labelled <c>[Prefix-]u{yyyyMMdd-HHmmss}-none[-Postfix]</c>,
    /// for builds that publish nothing. A stage named <c>none</c> in <c>versioneer.yml</c> replaces it. Only lowercase
    /// <c>none</c> counts.
    /// </summary>
    public const string NoneStage = "none";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    /// <summary>Finds the stage for a ref.</summary>
    /// <param name="stages">The stages.</param>
    /// <param name="gitRef">The ref, or <c>null</c> when it is unknown.</param>
    /// <returns>The stage, or <c>null</c> when none matches.</returns>
    /// <exception cref="FormatException">A stage's regex is invalid.</exception>
    public static StageMatch? Match(IReadOnlyList<StageConfig> stages, string? gitRef)
    {
        ArgumentNullException.ThrowIfNull(stages);
        foreach (var stage in stages)
        {
            if (stage.Match == null)
            {
                return Create(stage, null);
            }

            if (gitRef == null)
            {
                continue;
            }

            Regex regex;
            try
            {
                regex = new Regex(stage.Match, RegexOptions.CultureInvariant, Timeout);
            }
            catch (ArgumentException exception)
            {
                throw new FormatException($"Stage '{stage.Name}': the regex '{stage.Match}' is invalid: {exception.Message}", exception);
            }

            var match = regex.Match(gitRef);
            if (match.Success)
            {
                return Create(stage, match);
            }
        }

        return null;
    }

    /// <summary>
    /// Makes a prerelease identifier valid in SemVer and NuGet: characters other than letters, digits and <c>-</c>
    /// become <c>-</c>, so <c>feature/(?&lt;Postfix&gt;.+)</c> on <c>feature/login/form</c> gives <c>login-form</c>.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <returns>The sanitized value, or <c>null</c> when it is empty.</returns>
    public static string? Sanitize(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        var characters = value.ToCharArray();
        for (var i = 0; i < characters.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(characters[i]) && characters[i] != '-')
            {
                characters[i] = '-';
            }
        }

        return new string(characters);
    }

    /// <summary>
    /// Creates the match of a configured stage: its settings, with the prefix and postfix the stage sets, else the
    /// given ones (from the regex's groups, or from spt's stage file), sanitized.
    /// </summary>
    /// <param name="stage">The stage.</param>
    /// <param name="prefix">The prefix, used when the stage sets none.</param>
    /// <param name="postfix">The postfix, used when the stage sets none.</param>
    /// <param name="hotfixBranch">Whether the build is on a hotfix branch: the regex's <c>Hotfix</c> group took part in the match, or spt's stage file says so.</param>
    /// <returns>The match.</returns>
    public static StageMatch Create(StageConfig stage, string? prefix, string? postfix, bool hotfixBranch = false)
    {
        ArgumentNullException.ThrowIfNull(stage);
        return new StageMatch(
            stage.Name,
            stage.Stable ?? stage.Prerelease == null,
            stage.Prerelease,
            Sanitize(stage.Prefix ?? prefix),
            Sanitize(stage.Postfix ?? postfix),
            stage.Metadata,
            stage.MetadataFormat,
            hotfixBranch);
    }

    /// <summary>
    /// Creates the built-in stage <see cref="NoneStage"/>: always a prerelease, with the default prerelease label
    /// (<c>[Prefix-]u{yyyyMMdd-HHmmss}-none[-Postfix]</c>), no metadata, and the given prefix and postfix, sanitized.
    /// </summary>
    /// <param name="prefix">The prerelease prefix, or <c>null</c>.</param>
    /// <param name="postfix">The prerelease postfix, or <c>null</c>.</param>
    /// <param name="hotfixBranch">Whether the build is on a hotfix branch.</param>
    /// <returns>The match.</returns>
    public static StageMatch None(string? prefix, string? postfix, bool hotfixBranch) =>
        new(NoneStage, false, null, Sanitize(prefix), Sanitize(postfix), null, null, hotfixBranch);

    private static StageMatch Create(StageConfig stage, Match? match)
    {
        string? Group(string name) => match?.Groups[name] is { Success: true, Length: > 0 } group ? group.Value : null;
        return Create(stage, Group("Prefix"), Group("Postfix"), match?.Groups["Hotfix"].Success == true);
    }
}

/// <summary>The stage a run builds for. Only this result is sent to the server (plan §5.4).</summary>
/// <param name="Name">The stage name.</param>
/// <param name="IsStable">Whether the build is stable.</param>
/// <param name="PrereleaseFormat">The prerelease format.</param>
/// <param name="Prefix">The prerelease prefix.</param>
/// <param name="Postfix">The prerelease postfix.</param>
/// <param name="Metadata">The build metadata.</param>
/// <param name="MetadataFormat">The metadata format.</param>
/// <param name="HotfixBranch">Whether the build is on one of the stage's hotfix branches (ADR 0023), where a blank <c>--hotfix</c> looks for a hotfix.</param>
internal sealed record StageMatch(string Name, bool IsStable, string? PrereleaseFormat, string? Prefix, string? Postfix, string? Metadata, string? MetadataFormat, bool HotfixBranch = false);
