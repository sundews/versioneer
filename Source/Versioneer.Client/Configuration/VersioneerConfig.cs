// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersioneerConfig.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Configuration;

using System.Collections.Generic;
using Versioneer.Domain.Versioning;

/// <summary><c>versioneer.yml</c> (plan §10.1). Every setting can also be given on the command line, which wins.</summary>
/// <param name="Path">The file it was read from, or <c>null</c> when there is none.</param>
/// <param name="Server">The server's URL.</param>
/// <param name="Package">The package, <c>ecosystem/name</c>.</param>
/// <param name="Scheme">The scheme the client numbers with (default three-part).</param>
/// <param name="Base">The base version before the first release, or <c>null</c>.</param>
/// <param name="Stages">The stages in the order they are tried.</param>
/// <param name="Bump">Where a bump is taken from in the current run.</param>
/// <param name="Write">Manifests to write the version into, relative to the file.</param>
/// <param name="PatchStep">
/// The step ordinary patches count in (ADR 0023): 1, 10 or 100; above 1 only with the scheme three-part. Only this
/// file says it.
/// </param>
/// <param name="Remote">The git remote release tags and pending markers are fetched from and pushed to, or <c>null</c> for <c>origin</c>.</param>
/// <param name="MarkerPrefix">The prefix of the pending markers, or <c>null</c> for <c>refs/versioneer/pending/</c>.</param>
/// <param name="TagPattern">The pattern of the release tags, a prefix followed by <c>*</c>, or <c>null</c> for <c>v.*</c>; <c>--tag-pattern</c> wins.</param>
internal sealed record VersioneerConfig(
    string? Path,
    string? Server,
    string? Package,
    string? Scheme,
    BaseSetting? Base,
    IReadOnlyList<StageConfig> Stages,
    BumpConfig? Bump,
    IReadOnlyList<string> Write,
    int PatchStep = PatchSteps.Default,
    string? Remote = null,
    string? MarkerPrefix = null,
    string? TagPattern = null)
{
    /// <summary>Gets the configuration used when there is no file.</summary>
    public static VersioneerConfig Empty { get; } = new(null, null, null, null, null, [], null, [], PatchSteps.Default, null, null, null);

    /// <summary>Gets the folder relative paths are resolved against.</summary>
    public string BaseDirectory => this.Path == null ? System.IO.Directory.GetCurrentDirectory() : System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(this.Path))!;
}

/// <summary>The base version: a version, or a manifest to read it from.</summary>
/// <param name="Version">The version, e.g. <c>1.2</c>.</param>
/// <param name="From">A manifest (<c>*.csproj</c>, <c>*.props</c>, <c>Cargo.toml</c>, <c>package.json</c>).</param>
internal sealed record BaseSetting(string? Version, string? From);

/// <summary>A stage: matched against the git ref with a regex, as in spt.</summary>
/// <param name="Name">The stage name sent to the server.</param>
/// <param name="Match">
/// The regex, or <c>null</c> to match any ref (a fallback stage). Its <c>Prefix</c> and <c>Postfix</c> groups fill in
/// the prerelease prefix and postfix; its <c>Hotfix</c> group marks the stage's hotfix branches (ADR 0023).
/// </param>
/// <param name="Prerelease">The prerelease format, e.g. <c>u{DateTime}-{Stage}</c>; without one the stage is stable.</param>
/// <param name="Stable">Overrides whether the stage is stable.</param>
/// <param name="Prefix">The prerelease prefix; the regex's <c>Prefix</c> group if not set.</param>
/// <param name="Postfix">The prerelease postfix; the regex's <c>Postfix</c> group if not set.</param>
/// <param name="Metadata">The build metadata.</param>
/// <param name="MetadataFormat">The metadata format.</param>
internal sealed record StageConfig(
    string Name,
    string? Match,
    string? Prerelease,
    bool? Stable,
    string? Prefix,
    string? Postfix,
    string? Metadata,
    string? MetadataFormat);

/// <summary>Where a bump comes from (plan §3.3). A bump is never fixed in the configuration.</summary>
/// <param name="CommitMessage">Regexes matched against the commit message, keyed by bump (<c>major</c>, <c>minor</c>, <c>patch</c>).</param>
/// <param name="Input">An environment variable holding the bump, e.g. set from a workflow input.</param>
internal sealed record BumpConfig(IReadOnlyDictionary<string, string> CommitMessage, string? Input);
