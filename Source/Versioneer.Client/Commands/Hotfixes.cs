// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Hotfixes.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.ReleaseStore;
using Versioneer.Domain.Versioning;

/// <summary>The <c>--hotfix</c> option of <c>vnr prepare</c> and <c>vnr conclude</c> (ADR 0023).</summary>
internal enum HotfixOption
{
    /// <summary>Blank: as the stage says, so a hotfix is looked for on the stage's hotfix branches only.</summary>
    Stage,

    /// <summary><c>auto</c>: a hotfix is looked for, also off a hotfix branch.</summary>
    Auto,

    /// <summary><c>true</c>: a hotfix of the release base, without looking.</summary>
    True,

    /// <summary><c>false</c>: not a hotfix.</summary>
    False,
}

/// <summary>
/// The per-stage hotfix rule (ADR 0023): a build looks for a hotfix of its release base only on a hotfix branch, the
/// branches the <c>Hotfix</c> group of the stage's pattern matches, so main can't be taken for a hotfix; <c>--hotfix</c>
/// overrides that. On a prerelease stage, <c>vnr prepare</c> and <c>vnr conclude</c> look without a
/// lease, so the prerelease previews the hotfix the stable build would be.
/// </summary>
internal static class Hotfixes
{
    /// <summary>Parses <c>--hotfix</c>: blank follows the stage, <c>auto</c> looks, <c>true</c> and <c>false</c> decide.</summary>
    /// <param name="value">The value, or <c>null</c>.</param>
    /// <returns>The option.</returns>
    /// <exception cref="FormatException">It is another value.</exception>
    public static HotfixOption Parse(string? value) => Builds.OptionValue(value)?.ToLowerInvariant() switch
    {
        null => HotfixOption.Stage,
        "auto" => HotfixOption.Auto,
        "true" => HotfixOption.True,
        "false" => HotfixOption.False,
        _ => throw new FormatException($"--hotfix '{value}' must be auto, true or false. Leave it blank to look for a hotfix on the stage's hotfix branches only."),
    };

    /// <summary>
    /// Decides whether to look for a hotfix: blank looks on a hotfix branch only, <c>auto</c> always; <c>true</c> and
    /// <c>false</c> decide without looking. Logs why.
    /// </summary>
    /// <param name="option">The option.</param>
    /// <param name="hotfixBranch">Whether the build is on a hotfix branch of its stage.</param>
    /// <param name="stage">The stage's name, for the log.</param>
    /// <param name="session">The session, for the log.</param>
    /// <returns><c>null</c> to look for a hotfix; otherwise whether the build is one.</returns>
    public static bool? Decide(HotfixOption option, bool hotfixBranch, string stage, Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        switch (option)
        {
            case HotfixOption.True:
                return true;
            case HotfixOption.False:
                return false;
            case HotfixOption.Auto:
                session.Log(hotfixBranch
                    ? $"--hotfix auto: looking for a hotfix of the release base (on a hotfix branch: stage {stage} matched Hotfix)."
                    : $"--hotfix auto: looking for a hotfix of the release base although not on a hotfix branch (stage {stage} matched no Hotfix group).");
                return null;
            default:
                if (hotfixBranch)
                {
                    session.Log($"On a hotfix branch (stage {stage} matched Hotfix): looking for a hotfix of the release base.");
                    return null;
                }

                session.Log($"Not a hotfix branch (stage {stage} matched no Hotfix group), so not a hotfix.");
                return false;
        }
    }

    /// <summary>
    /// Decides the hotfix of a prerelease, which takes no lease (ADR 0023): when the stage's rule or <c>--hotfix</c>
    /// asks for it and the patch step as it counts (from <c>versioneer.yml</c>) is above 1, loads the release catalog,
    /// finds the release base on the history of the commit and looks for a hotfix of it, as <c>vnr prepare</c> does for a
    /// stable build. Otherwise reads nothing. <c>--hotfix true</c> needs a release base and a step above 1. A hotfix
    /// branch still needs the full history, also in a shallow clone.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="package">The package, for messages.</param>
    /// <param name="history">The repository's history.</param>
    /// <param name="tagPattern">The tag pattern, for the log.</param>
    /// <param name="load">Loads the release catalog; only called when it is needed.</param>
    /// <param name="commit">Gets the commit that is built, and where it came from; only called when it is needed.</param>
    /// <param name="option">The <c>--hotfix</c> option.</param>
    /// <param name="hotfixBranch">Whether the build is on a hotfix branch of its stage.</param>
    /// <param name="stage">The stage's name, for the log.</param>
    /// <param name="patchStep">The patch step as it counts.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The release base, whose <see cref="ReleaseBase.Found.Hotfix"/> tells whether the build is a hotfix of it; <c>null</c> when it wasn't looked for.</returns>
    /// <exception cref="FormatException">The clone can't show the release base, or <c>--hotfix true</c> can't be a hotfix.</exception>
    public static async Task<ReleaseBase.Found?> PrereleaseAsync(
        Session session,
        string package,
        IRepositoryHistory history,
        string tagPattern,
        Func<CancellationToken, Task<LoadedReleases>> load,
        Func<CancellationToken, Task<(string? Commit, string Source)>> commit,
        HotfixOption option,
        bool hotfixBranch,
        string stage,
        int patchStep,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(load);
        ArgumentNullException.ThrowIfNull(commit);
        var decided = Decide(option, hotfixBranch, stage, session);
        if (decided == false)
        {
            if (option == HotfixOption.False)
            {
                session.Log("--hotfix false: an ordinary prerelease, without looking for releases on other histories.");
            }

            return null;
        }

        if (patchStep <= PatchSteps.Default)
        {
            if (decided == true)
            {
                throw new FormatException($"--hotfix true, but {package} counts its patches in steps of 1, which leaves no room for a hotfix (HotfixNotAllowed). Leave --hotfix blank, or set patchStep in versioneer.yml to 10 or 100.");
            }

            session.Log($"{package} counts its patches in steps of 1, which leaves no room for hotfixes: an ordinary prerelease.");
            return null;
        }

        var directory = session.Context.WorkingDirectory;
        await ReleaseBase.RequireHistoryAsync(history, directory, cancellationToken).ConfigureAwait(false);
        var (built, source) = await commit(cancellationToken).ConfigureAwait(false);
        if (built == null || await history.ResolveRevisionAsync(built, cancellationToken).ConfigureAwait(false) == null)
        {
            throw new FormatException($"The commit{(built == null ? string.Empty : $" {built}")} ({source}) isn't in this repository, so its release base can't be found.");
        }

        var loaded = await load(cancellationToken).ConfigureAwait(false);
        var found = await ReleaseBase.FromCatalogAsync(session, history, loaded.Catalog, loaded.Base, tagPattern, built, decided == true ? PatchSteps.Default : patchStep, true, cancellationToken).ConfigureAwait(false);
        if (decided == true)
        {
            if (found.Version == null)
            {
                throw new FormatException($"--hotfix true, but no release of {package} is on the history of {ReleaseBase.Short(built)}: there is no release base to make a hotfix of.");
            }

            found = found with { Hotfix = true };
            session.Log($"--hotfix true: a hotfix of {found.Version}, without looking for releases on other histories.");
        }

        return found;
    }
}
