// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseRemedies.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

/// <summary>
/// The ways out that <see cref="ReleaseRules"/> names in its refusals. They depend on where the caller keeps the patch
/// step and the releases: vnr reads them from versioneer.yml and the release tags and pending markers in git
/// (<see cref="Client"/>).
/// </summary>
/// <param name="PatchStep">How to make room for hotfixes when the patch step is 1, completing "…, or {PatchStep}.".</param>
/// <param name="NoRelease">
/// What to do when releases exist but none is on the build's history, completing "… none is in this commit's history:
/// {NoRelease}.".
/// </param>
/// <param name="NotHotfix">How a stable build that isn't a hotfix gets out of a hotfix refusal, completing "…, or {NotHotfix}.".</param>
/// <param name="NotHotfixPreview">How a prerelease that isn't a hotfix gets out of a hotfix refusal, completing "If this build isn't a hotfix, {NotHotfixPreview}.".</param>
public sealed record ReleaseRemedies(string PatchStep, string NoRelease, string NotHotfix, string NotHotfixPreview)
{
    /// <summary>Gets the ways out vnr names when it numbers from release tags and pending markers: versioneer.yml and git.</summary>
    public static ReleaseRemedies Client { get; } = new(
        "set patchStep in versioneer.yml to 10 or 100",
        "release tags or markers exist on other histories; build from a commit that contains one, or fetch them",
        "build it with --hotfix false (vnr prepare and vnr conclude) and bump to a new line",
        "build it with --hotfix false");
}
