// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseNaming.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using NuGet.Versioning;
using Versioneer.Client.Configuration;

/// <summary>
/// How release tags and pending markers are named. A release tag is the tag prefix followed by the version's normalized
/// string, as SPP's <c>ReleaseTagFormat</c> names it (<c>v.{Version}</c> gives <c>v.1.3.20</c>; a zero revision is left
/// out, so 1.3.1.0 is <c>v.1.3.1</c>); a pending marker is the marker prefix followed by the tag's name, e.g.
/// <c>refs/versioneer/pending/v.1.3.20</c>. Refs are read by their parsed version, so an equivalent name such as
/// <c>v.1.3.1.0</c> counts as the same version.
/// </summary>
internal sealed record ReleaseNaming
{
    /// <summary>The tag pattern used when neither <c>--tag-pattern</c> nor <c>versioneer.yml</c> gives one.</summary>
    public const string DefaultTagPattern = "v.*";

    /// <summary>The marker prefix used when <c>versioneer.yml</c> gives none.</summary>
    public const string DefaultMarkerPrefix = "refs/versioneer/pending/";

    /// <summary>The remote used when neither <c>--remote</c> nor <c>versioneer.yml</c> gives one.</summary>
    public const string DefaultRemote = "origin";

    /// <summary>The namespace of tags.</summary>
    public const string TagsNamespace = "refs/tags/";

    private const string GlobCharacters = "*?[\\";

    private static readonly string[] ForbiddenMarkerNamespaces = [TagsNamespace, "refs/heads/", "refs/remotes/"];

    /// <summary>Initializes a new instance of the <see cref="ReleaseNaming"/> class.</summary>
    /// <param name="tagPrefix">The literal prefix of the release tags, e.g. <c>v.</c> or <c>Unit/v.</c>.</param>
    /// <param name="markerPrefix">The prefix of the pending markers, e.g. <c>refs/versioneer/pending/</c>.</param>
    /// <param name="remote">The remote, e.g. <c>origin</c>.</param>
    /// <exception cref="FormatException">A value is invalid.</exception>
    public ReleaseNaming(string tagPrefix, string markerPrefix, string remote)
    {
        this.TagPrefix = CheckTagPrefix(tagPrefix, tagPrefix + "*");
        this.MarkerPrefix = CheckMarkerPrefix(markerPrefix);
        this.Remote = CheckRemote(remote);
    }

    /// <summary>Gets the literal prefix of the release tags, e.g. <c>v.</c>.</summary>
    public string TagPrefix { get; }

    /// <summary>Gets the prefix of the pending markers, e.g. <c>refs/versioneer/pending/</c>.</summary>
    public string MarkerPrefix { get; }

    /// <summary>Gets the remote, e.g. <c>origin</c>.</summary>
    public string Remote { get; }

    /// <summary>Gets the remote for messages: a URL without the user name, password or token it may hold.</summary>
    public string RemoteName
    {
        get
        {
            var start = this.Remote.IndexOf("://", StringComparison.Ordinal) + 3;
            if (start < 3 || !this.Remote.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                return this.Remote;
            }

            var path = this.Remote.IndexOfAny(['/', '?', '#'], start);
            var at = this.Remote.LastIndexOf('@', path < 0 ? this.Remote.Length - 1 : path);
            return at < start ? this.Remote : $"{this.Remote[..start]}***{this.Remote[at..]}";
        }
    }

    /// <summary>Gets the tag pattern, the tag prefix followed by <c>*</c>.</summary>
    public string TagPattern => this.TagPrefix + "*";

    /// <summary>
    /// Resolves the naming the way <c>vnr prepare</c>, <c>vnr conclude</c> and <c>vnr complete</c> all do: an option
    /// wins over <c>versioneer.yml</c>, which wins over the default.
    /// </summary>
    /// <param name="config">The configuration.</param>
    /// <param name="tagPatternOption"><c>--tag-pattern</c>, or blank.</param>
    /// <param name="remoteOption"><c>--remote</c>, or blank.</param>
    /// <returns>The naming.</returns>
    /// <exception cref="FormatException">A value is invalid.</exception>
    public static ReleaseNaming Resolve(VersioneerConfig config, string? tagPatternOption, string? remoteOption)
    {
        ArgumentNullException.ThrowIfNull(config);
        return Create(
            NullIfBlank(tagPatternOption) ?? config.TagPattern,
            config.MarkerPrefix,
            NullIfBlank(remoteOption) ?? config.Remote);
    }

    /// <summary>Creates the naming from a tag pattern, with defaults for missing values.</summary>
    /// <param name="tagPattern">The tag pattern, e.g. <c>v.*</c>, or <c>null</c> for <see cref="DefaultTagPattern"/>.</param>
    /// <param name="markerPrefix">The marker prefix, or <c>null</c> for <see cref="DefaultMarkerPrefix"/>.</param>
    /// <param name="remote">The remote, or <c>null</c> for <see cref="DefaultRemote"/>.</param>
    /// <returns>The naming.</returns>
    /// <exception cref="FormatException">A value is invalid.</exception>
    public static ReleaseNaming Create(string? tagPattern, string? markerPrefix, string? remote) =>
        new(TagPrefixOf(tagPattern ?? DefaultTagPattern), markerPrefix ?? DefaultMarkerPrefix, remote ?? DefaultRemote);

    /// <summary>Gets the literal prefix of a tag pattern: the pattern must be a prefix followed by one <c>*</c>.</summary>
    /// <param name="tagPattern">The pattern, e.g. <c>v.*</c> or <c>Unit/v.*</c>.</param>
    /// <returns>The prefix, e.g. <c>v.</c> or <c>Unit/v.</c>.</returns>
    /// <exception cref="FormatException">The pattern isn't a prefix followed by <c>*</c>.</exception>
    public static string TagPrefixOf(string tagPattern)
    {
        ArgumentNullException.ThrowIfNull(tagPattern);
        var trimmed = tagPattern.Trim();
        if (!trimmed.EndsWith('*'))
        {
            throw new FormatException($"The tag pattern '{trimmed}' must be the tags' prefix followed by *, e.g. {DefaultTagPattern} or Unit/v.*.");
        }

        return CheckTagPrefix(trimmed[..^1], trimmed);
    }

    /// <summary>Checks a marker prefix: under <c>refs/</c> but not <c>refs/tags/</c>, <c>refs/heads/</c> or <c>refs/remotes/</c>, ending with <c>/</c>.</summary>
    /// <param name="markerPrefix">The prefix to check.</param>
    /// <returns>The prefix, unchanged.</returns>
    /// <exception cref="FormatException">It is invalid.</exception>
    public static string CheckMarkerPrefix(string markerPrefix)
    {
        ArgumentNullException.ThrowIfNull(markerPrefix);
        if (!markerPrefix.StartsWith("refs/", StringComparison.Ordinal)
            || !markerPrefix.EndsWith('/')
            || markerPrefix.Length <= "refs/".Length
            || Array.Exists(ForbiddenMarkerNamespaces, x => markerPrefix.StartsWith(x, StringComparison.Ordinal))
            || !IsRefText(markerPrefix))
        {
            throw new FormatException($"The marker prefix '{markerPrefix}' must start with refs/, not be under refs/tags/, refs/heads/ or refs/remotes/, end with / and hold no white space, glob characters or '..', e.g. {DefaultMarkerPrefix}.");
        }

        return markerPrefix;
    }

    /// <summary>Checks a remote: a name or URL that isn't blank, holds no white space and doesn't start with <c>-</c>.</summary>
    /// <param name="remote">The remote to check.</param>
    /// <returns>The remote, unchanged.</returns>
    /// <exception cref="FormatException">It is invalid.</exception>
    public static string CheckRemote(string remote)
    {
        ArgumentNullException.ThrowIfNull(remote);
        if (remote.Length == 0 || remote.StartsWith('-') || HasWhiteSpaceOrControl(remote))
        {
            throw new FormatException($"The remote '{remote}' must be a remote's name or URL, e.g. {DefaultRemote}: not blank, without white space, and not starting with -.");
        }

        return remote;
    }

    /// <summary>Gets the name of a version's release tag, e.g. <c>v.1.3.20</c>, without metadata.</summary>
    /// <param name="version">The version.</param>
    /// <returns>The name.</returns>
    public string TagName(NuGetVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return this.TagPrefix + version.ToNormalizedString();
    }

    /// <summary>Gets the ref of a version's release tag, e.g. <c>refs/tags/v.1.3.20</c>.</summary>
    /// <param name="version">The version.</param>
    /// <returns>The ref.</returns>
    public string TagRef(NuGetVersion version) => TagsNamespace + this.TagName(version);

    /// <summary>Gets the ref of a version's pending marker, e.g. <c>refs/versioneer/pending/v.1.3.20</c>.</summary>
    /// <param name="version">The version.</param>
    /// <returns>The ref.</returns>
    public string MarkerRef(NuGetVersion version) => this.MarkerPrefix + this.TagName(version);

    /// <summary>Gets the patterns that list release tags and pending markers, for <c>git for-each-ref</c> and <c>git ls-remote</c>.</summary>
    /// <returns>The patterns, e.g. <c>refs/tags/v.*</c> and <c>refs/versioneer/pending/v.*</c>.</returns>
    public IReadOnlyList<string> ListPatterns() => [TagsNamespace + this.TagPattern, this.MarkerPrefix + this.TagPattern];

    /// <summary>
    /// Gets the refspecs that fetch release tags and pending markers, forced so moved or deleted refs follow the
    /// remote: <c>+refs/tags/v.*:refs/tags/v.*</c> and <c>+refs/versioneer/pending/*:refs/versioneer/pending/*</c>.
    /// </summary>
    /// <returns>The refspecs.</returns>
    public IReadOnlyList<string> FetchRefspecs() =>
    [
        $"+{TagsNamespace}{this.TagPattern}:{TagsNamespace}{this.TagPattern}",
        $"+{this.MarkerPrefix}*:{this.MarkerPrefix}*",
    ];

    /// <summary>Reads the version of a release tag or pending marker; only stable versions count.</summary>
    /// <param name="refName">The full ref name, e.g. <c>refs/tags/v.1.3.20</c>.</param>
    /// <param name="version">The version.</param>
    /// <param name="kind">Whether the ref is a release tag or a pending marker.</param>
    /// <returns><c>true</c> if the ref is one with a stable version.</returns>
    public bool TryParseRef(string refName, [NotNullWhen(true)] out NuGetVersion? version, out ReleaseRefKind kind)
    {
        ArgumentNullException.ThrowIfNull(refName);
        version = null;
        kind = ReleaseRefKind.Release;
        string text;
        if (refName.StartsWith(TagsNamespace + this.TagPrefix, StringComparison.Ordinal))
        {
            text = refName[(TagsNamespace.Length + this.TagPrefix.Length)..];
        }
        else if (refName.StartsWith(this.MarkerPrefix + this.TagPrefix, StringComparison.Ordinal))
        {
            text = refName[(this.MarkerPrefix.Length + this.TagPrefix.Length)..];
            kind = ReleaseRefKind.Pending;
        }
        else
        {
            return false;
        }

        if (text.Length == 0 || text.Trim().Length != text.Length || !NuGetVersion.TryParse(text, out var parsed) || parsed.IsPrerelease)
        {
            return false;
        }

        version = parsed;
        return true;
    }

    /// <summary>Gets a value indicating whether a ref is named as a release tag or a pending marker, whether or not a version follows the prefix.</summary>
    /// <param name="refName">The full ref name.</param>
    /// <returns><c>true</c> if it is.</returns>
    public bool IsInPattern(string refName)
    {
        ArgumentNullException.ThrowIfNull(refName);
        return refName.StartsWith(TagsNamespace + this.TagPrefix, StringComparison.Ordinal) || refName.StartsWith(this.MarkerPrefix + this.TagPrefix, StringComparison.Ordinal);
    }

    /// <summary>Reads the version in a tag's name, a prerelease too.</summary>
    /// <param name="tagName">The tag's name, e.g. <c>v.1.3.20</c>, also the part of a marker's name after the marker prefix.</param>
    /// <param name="version">The version.</param>
    /// <returns><c>true</c> if the name is the tag prefix followed by a version.</returns>
    public bool TryParseName(string tagName, [NotNullWhen(true)] out NuGetVersion? version)
    {
        ArgumentNullException.ThrowIfNull(tagName);
        version = null;
        return tagName.StartsWith(this.TagPrefix, StringComparison.Ordinal)
            && tagName[this.TagPrefix.Length..] is { Length: > 0 } text
            && text.Trim().Length == text.Length
            && NuGetVersion.TryParse(text, out version);
    }

    /// <summary>
    /// Gets a value indicating whether a ref is the release tag or pending marker of a version, by parsed version, so
    /// <c>v.1.3.1.0</c> is a ref of 1.3.1.
    /// </summary>
    /// <param name="refName">The full ref name.</param>
    /// <param name="version">The version.</param>
    /// <param name="kind">Whether the ref is a release tag or a pending marker.</param>
    /// <returns><c>true</c> if it is.</returns>
    public bool IsRefOf(string refName, NuGetVersion version, out ReleaseRefKind kind)
    {
        ArgumentNullException.ThrowIfNull(version);
        return this.TryParseRef(refName, out var parsed, out kind) && VersionComparer.Version.Equals(parsed, version);
    }

    private static string CheckTagPrefix(string tagPrefix, string pattern)
    {
        ArgumentNullException.ThrowIfNull(tagPrefix);
        if (tagPrefix.Length == 0)
        {
            throw new FormatException($"The tag pattern '{pattern}' has no prefix before *: release tags need one, e.g. {DefaultTagPattern}, so fetching and pruning them leaves other tags alone.");
        }

        if (tagPrefix.StartsWith('/') || tagPrefix.StartsWith('-') || tagPrefix.StartsWith(TagsNamespace, StringComparison.Ordinal) || !IsRefText(tagPrefix))
        {
            throw new FormatException($"The tag pattern '{pattern}' must be the tags' prefix followed by *, e.g. {DefaultTagPattern} or Unit/v.*: the prefix holds no white space, glob characters, '..' or ':', and doesn't start with / or -.");
        }

        return tagPrefix;
    }

    private static bool IsRefText(string text)
    {
        if (text.Contains("..", StringComparison.Ordinal) || text.Contains("//", StringComparison.Ordinal) || text.Contains("@{", StringComparison.Ordinal) || text.Contains("/.", StringComparison.Ordinal) || text.StartsWith('.'))
        {
            return false;
        }

        foreach (var character in text)
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character) || GlobCharacters.Contains(character, StringComparison.Ordinal) || character is '~' or '^' or ':')
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasWhiteSpaceOrControl(string text)
    {
        foreach (var character in text)
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character))
            {
                return true;
            }
        }

        return false;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
