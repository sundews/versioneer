// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ImportSources.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Import;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.Api;
using Versioneer.Client.Runs;
using Versioneer.Feeds;

/// <summary>
/// The client-side import sources (plan §4.1, ADR 0011): parsing <c>--from</c>, and reading <c>git</c> tags and
/// <c>file</c> lists. Feeds are read by <see cref="FeedImport"/>.
/// </summary>
internal static class ImportSources
{
    /// <summary>The default tag format.</summary>
    public const string DefaultTagFormat = "v{Version}";

    private const string VersionPlaceholder = "{Version}";

    /// <summary>
    /// Parses <c>--from &lt;type&gt;[:&lt;location&gt;]</c>, split on the first <c>:</c> (URLs have more):
    /// <c>git:&lt;remote or URL&gt;</c>, <c>file:&lt;path&gt;</c>, or a feed (ADR 0016) such as
    /// <c>nuget-v3[:&lt;service index URL&gt;]</c>, <c>npm[:&lt;registry URL&gt;]</c> or
    /// <c>cargo-sparse[:&lt;index URL&gt;]</c>, whose location is empty for the public registry.
    /// </summary>
    /// <param name="from">The option.</param>
    /// <returns>The type and the location: the remote, the path, or the feed URL (empty for the source's default).</returns>
    /// <exception cref="FormatException">It names another source, or one that can't be read yet.</exception>
    public static (string Type, string Location) ParseFrom(string from)
    {
        var type = SourceType(from);
        var trimmed = from.Trim();
        var location = trimmed.Length == type.Length ? string.Empty : trimmed[(type.Length + 1)..].Trim();
        return type switch
        {
            FeedSources.Git => (type, location.Length == 0 ? "origin" : location),
            FeedSources.File when location.Length > 0 => (type, location),
            FeedSources.File => throw new FormatException("--from file: needs a path, e.g. file:versions.txt."),
            _ when FeedSources.Find(type) != null => (type, location),
            "pypi-simple" or "maven" or "oci" =>
                throw new FormatException($"Importing from {type} feeds isn't supported yet. Use {string.Join(", ", FeedSources.All.Select(x => x.Type))}, git:<remote> or file:<path>."),
            _ => throw new FormatException($"'{from}' isn't an import source. Use {string.Join(", ", FeedSources.All.Select(x => $"{x.Type}[:<url>]"))}, git:<remote> (default origin) or file:<path>."),
        };
    }

    /// <summary>Gets the source type of <c>--from &lt;type&gt;[:&lt;location&gt;]</c>: the part before the first <c>:</c>.</summary>
    /// <param name="from">The option.</param>
    /// <returns>The type, e.g. <c>git</c> or <c>nuget-v3</c>; not checked.</returns>
    public static string SourceType(string from)
    {
        ArgumentNullException.ThrowIfNull(from);
        var trimmed = from.Trim();
        var colon = trimmed.IndexOf(':', StringComparison.Ordinal);
        return colon < 0 ? trimmed : trimmed[..colon];
    }

    /// <summary>
    /// Reads the tags of a git remote, e.g. <c>v1.2.3</c> with the format <c>v{Version}</c>, with the commit each tag
    /// points to (ADR 0021): an annotated tag's peeled commit (the <c>^{}</c> line), a lightweight tag's own.
    /// </summary>
    /// <param name="workingDirectory">The repository.</param>
    /// <param name="remote">A remote name or URL.</param>
    /// <param name="tagFormat">The tag format; must contain <c>{Version}</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The versions.</returns>
    /// <exception cref="FormatException">The format is invalid, or git failed.</exception>
    public static async Task<ImportList> ReadGitTagsAsync(string workingDirectory, string remote, string tagFormat, CancellationToken cancellationToken)
    {
        var pattern = TagPattern(tagFormat);
        var (exitCode, output, error) = await Git.RunAsync(workingDirectory, cancellationToken, "ls-remote", "--tags", remote).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new FormatException($"git ls-remote --tags {remote} failed: {error.Trim()}");
        }

        var url = remote;
        if (!LooksLikeUrl(remote))
        {
            var (urlExitCode, urlOutput, _) = await Git.RunAsync(workingDirectory, cancellationToken, "remote", "get-url", remote).ConfigureAwait(false);
            url = urlExitCode == 0 && urlOutput.Trim() is { Length: > 0 } resolved ? resolved : remote;
        }

        // Each tag in order, with its object; an annotated tag is followed by its peeled commit, "<sha>\t<ref>^{}".
        var tags = new List<string>();
        var commits = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var line in Git.NormalizeNewLines(output).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOf('\t', StringComparison.Ordinal);
            var tag = tab < 0 ? line : line[(tab + 1)..];
            tag = tag.StartsWith("refs/tags/", StringComparison.Ordinal) ? tag["refs/tags/".Length..] : tag;
            var commit = tab < 0 ? null : CommitOf(line[..tab]);
            if (tag.EndsWith("^{}", StringComparison.Ordinal))
            {
                commits[tag[..^"^{}".Length]] = commit;
                continue;
            }

            if (commits.TryAdd(tag, commit))
            {
                tags.Add(tag);
            }
        }

        var versions = new List<ImportedVersion>();
        var ignored = new List<string>();
        foreach (var tag in tags)
        {
            if (pattern.Match(tag) is { Success: true } match)
            {
                versions.Add(new ImportedVersion(match.Groups["Version"].Value, Commit: commits[tag]));
            }
            else
            {
                ignored.Add(tag);
            }
        }

        return new ImportList(new ImportSource("git", WithoutCredentials(url), null), Distinct(versions), ignored);
    }

    /// <summary>
    /// Reads a version list: one version per line (blank lines and <c>#</c> comments are skipped), or JSON: an array
    /// of versions or of <c>{ "version", "state", "publishedAt", "commit" }</c>, optionally under <c>"versions"</c>; the
    /// commit is the one the version was built from (ADR 0021).
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>The versions.</returns>
    /// <exception cref="FormatException">The file is invalid.</exception>
    public static ImportList ReadFile(string path)
    {
        if (!File.Exists(path))
        {
            throw new FormatException($"The version list '{path}' doesn't exist.");
        }

        var text = File.ReadAllText(path);
        var trimmed = text.TrimStart();
        var versions = trimmed.StartsWith('[') || trimmed.StartsWith('{') ? ReadJson(text, path) : ReadLines(text);
        return new ImportList(new ImportSource("file", null, null), Distinct(versions), []);
    }

    /// <summary>Turns a tag format into a regex.</summary>
    /// <param name="tagFormat">The format, e.g. <c>v{Version}</c> or SPP's <c>v.{Version}</c>.</param>
    /// <returns>The regex.</returns>
    /// <exception cref="FormatException">The format has no <c>{Version}</c>.</exception>
    public static Regex TagPattern(string tagFormat)
    {
        ArgumentNullException.ThrowIfNull(tagFormat);
        var index = tagFormat.IndexOf(VersionPlaceholder, StringComparison.Ordinal);
        if (index < 0)
        {
            throw new FormatException($"The tag format '{tagFormat}' needs {VersionPlaceholder}, e.g. v{VersionPlaceholder}.");
        }

        var prefix = Regex.Escape(tagFormat[..index]);
        var suffix = Regex.Escape(tagFormat[(index + VersionPlaceholder.Length)..]);
        return new Regex($"^{prefix}(?<Version>[0-9][^/]*?){suffix}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    /// <summary>Removes a user name and password from a URL before it is sent to the server.</summary>
    /// <param name="url">The URL.</param>
    /// <returns>The URL without credentials.</returns>
    public static string WithoutCredentials(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.UserInfo.Length > 0)
        {
            return new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty }.Uri.ToString();
        }

        return url;
    }

    private static bool LooksLikeUrl(string remote) =>
        remote.Contains("://", StringComparison.Ordinal) || remote.Contains('@', StringComparison.Ordinal) || remote.Contains('/', StringComparison.Ordinal) || remote.Contains('\\', StringComparison.Ordinal);

    private static List<ImportedVersion> ReadLines(string text) =>
        [.. Git.NormalizeNewLines(text).Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0 && !x.StartsWith('#')).Select(x => new ImportedVersion(x))];

    private static List<ImportedVersion> ReadJson(string text, string path)
    {
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("versions", out var list))
            {
                root = list;
            }

            if (root.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException($"{path}: expected an array of versions, or {{ \"versions\": [...] }}.");
            }

            var versions = new List<ImportedVersion>();
            foreach (var item in root.EnumerateArray())
            {
                versions.Add(item.ValueKind switch
                {
                    JsonValueKind.String => new ImportedVersion(item.GetString()!),
                    JsonValueKind.Object when String(item, "version") is { } version => new ImportedVersion(version, String(item, "state"), Time(String(item, "publishedAt"), path), String(item, "commit")),
                    _ => throw new FormatException($"{path}: each entry must be a version string or an object with \"version\"."),
                });
            }

            return versions;
        }
        catch (JsonException exception)
        {
            throw new FormatException($"{path} isn't valid JSON: {exception.Message}", exception);
        }
    }

    private static string? String(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTime? Time(string? value, string path)
    {
        if (value == null)
        {
            return null;
        }

        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time)
            ? time
            : throw new FormatException($"{path}: '{value}' isn't a time; use ISO 8601, e.g. 2026-11-28T10:00:00Z.");
    }

    private static string? CommitOf(string value)
    {
        var sha = value.Trim();
        return sha.Length is 40 or 64 && sha.All(char.IsAsciiHexDigit) ? sha.ToLowerInvariant() : null;
    }

    private static List<ImportedVersion> Distinct(List<ImportedVersion> versions) =>
        [.. versions.DistinctBy(x => x.Version, StringComparer.Ordinal)];
}

/// <summary>Versions read by <c>vnr import</c>, and the source they came from.</summary>
/// <param name="Source">The source, sent with the versions.</param>
/// <param name="Versions">The versions.</param>
/// <param name="Ignored">Entries that didn't match, e.g. tags outside the tag format.</param>
internal sealed record ImportList(ImportSource Source, IReadOnlyList<ImportedVersion> Versions, IReadOnlyList<string> Ignored);
