// --------------------------------------------------------------------------------------------------------------------
// <copyright file="CargoManifest.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Manifests;

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

/// <summary>
/// <c>package.version</c> and <c>workspace.package.version</c> in <c>Cargo.toml</c>. A crate that inherits its version
/// (<c>version.workspace = true</c>) gets it from the workspace root, so writing the root's <c>Cargo.toml</c>
/// versions every member that inherits.
/// </summary>
internal static class CargoManifest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);
    private static readonly Regex Header = new(@"^\s*\[(?<Table>[^\[\]]+)\]\s*(?:#.*)?$", RegexOptions.CultureInvariant, Timeout);
    private static readonly Regex VersionKey = new(@"^(?<Before>\s*version\s*=\s*)(?<Quote>[""'])(?<Value>[^""']*)\k<Quote>(?<After>.*)$", RegexOptions.CultureInvariant, Timeout);
    private static readonly Regex NameKey = new(@"^\s*name\s*=", RegexOptions.CultureInvariant, Timeout);

    /// <summary>Reads the version: the package's, else the workspace's.</summary>
    /// <param name="text">The file's text.</param>
    /// <returns>The version, or <c>null</c>.</returns>
    public static string? ReadVersion(string text)
    {
        var lines = Lines(text);
        return Find(lines, "package") is { } package ? package.Value : Find(lines, "workspace.package")?.Value;
    }

    /// <summary>Writes the version into <c>package</c> and <c>workspace.package</c>.</summary>
    /// <param name="text">The file's text.</param>
    /// <param name="version">The version.</param>
    /// <param name="path">The file, for errors.</param>
    /// <returns>The new text.</returns>
    /// <exception cref="FormatException">The file has neither table.</exception>
    public static string WriteVersion(string text, string version, string path)
    {
        var newLine = Manifests.NewLineOf(text);
        var lines = Lines(text);
        var workspace = Find(lines, "workspace.package");
        if (workspace is { } workspaceVersion)
        {
            Replace(lines, workspaceVersion.Line, version);
        }

        var packageStart = TableStart(lines, "package");
        if (packageStart >= 0)
        {
            if (Find(lines, "package") is { } packageVersion)
            {
                Replace(lines, packageVersion.Line, version);
            }
            else if (!InheritsVersion(lines, packageStart))
            {
                lines.Insert(InsertionLine(lines, packageStart), $"version = \"{version}\"");
            }
            else if (workspace == null)
            {
                throw new FormatException($"{path}: the crate inherits its version from the workspace (version.workspace = true). Write the workspace root's Cargo.toml instead.");
            }
        }
        else if (workspace == null)
        {
            throw new FormatException($"{path}: there is no [package] or [workspace.package] version to write.");
        }

        return string.Join(newLine, lines);
    }

    private static void Replace(List<string> lines, int line, string version)
    {
        var match = VersionKey.Match(lines[line]);
        lines[line] = $"{match.Groups["Before"].Value}\"{version}\"{match.Groups["After"].Value}";
    }

    private static int InsertionLine(List<string> lines, int tableStart)
    {
        for (var i = tableStart + 1; i < lines.Count && !Header.IsMatch(lines[i]); i++)
        {
            if (NameKey.IsMatch(lines[i]))
            {
                return i + 1;
            }
        }

        return tableStart + 1;
    }

    private static List<string> Lines(string text) => [.. text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')];

    private static int TableStart(List<string> lines, string table)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (Header.Match(lines[i]) is { Success: true } header && header.Groups["Table"].Value.Trim() == table)
            {
                return i;
            }
        }

        return -1;
    }

    private static (int Line, string Value)? Find(List<string> lines, string table)
    {
        var start = TableStart(lines, table);
        if (start < 0)
        {
            return null;
        }

        for (var i = start + 1; i < lines.Count && !Header.IsMatch(lines[i]); i++)
        {
            if (VersionKey.Match(lines[i]) is { Success: true } match)
            {
                return (i, match.Groups["Value"].Value);
            }
        }

        return null;
    }

    private static bool InheritsVersion(List<string> lines, int start)
    {
        for (var i = start + 1; i < lines.Count && !Header.IsMatch(lines[i]); i++)
        {
            var line = lines[i].Replace(" ", string.Empty, StringComparison.Ordinal);
            if (line.StartsWith("version.workspace=true", StringComparison.Ordinal) || line.StartsWith("version={workspace=true", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
