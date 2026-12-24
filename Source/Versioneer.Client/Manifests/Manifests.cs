// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Manifests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Manifests;

using System;
using System.IO;
using System.Text;

/// <summary>
/// Reads the base version from a manifest and writes the version into it (plan §10.2): MSBuild files
/// (<c>Directory.Build.props</c>, <c>*.csproj</c>, …), <c>Cargo.toml</c> and <c>package.json</c>. Files are edited
/// as text, so formatting, comments, line endings and a byte order mark are kept.
/// </summary>
internal static class Manifests
{
    /// <summary>Reads the version in a manifest.</summary>
    /// <param name="path">The manifest.</param>
    /// <returns>The version, or <c>null</c> when the file has none.</returns>
    /// <exception cref="FormatException">The file isn't a supported manifest, or its version can't be read.</exception>
    public static string? ReadVersion(string path)
    {
        var (text, _) = Read(path);
        return KindOf(path) switch
        {
            ManifestKind.MsBuild => MsBuildManifest.ReadVersion(text, path),
            ManifestKind.Cargo => CargoManifest.ReadVersion(text),
            _ => PackageJsonManifest.ReadVersion(text, path),
        };
    }

    /// <summary>Writes a version into a manifest.</summary>
    /// <param name="path">The manifest.</param>
    /// <param name="version">The version.</param>
    /// <exception cref="FormatException">The file isn't a supported manifest, or can't be updated.</exception>
    public static void WriteVersion(string path, string version)
    {
        var (updated, encoding) = Update(path, version);
        File.WriteAllText(path, updated, encoding);
    }

    /// <summary>Checks that a version can be written into a manifest, without writing it.</summary>
    /// <param name="path">The manifest.</param>
    /// <exception cref="FormatException">The file doesn't exist, isn't a supported manifest, or can't be updated.</exception>
    public static void CheckWritable(string path) => Update(path, "0.0.0");

    /// <summary>Gets the kind of manifest from the file name.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The kind.</returns>
    /// <exception cref="FormatException">The file isn't a supported manifest.</exception>
    public static ManifestKind KindOf(string path)
    {
        var name = Path.GetFileName(path);
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".props" or ".targets" or ".csproj" or ".fsproj" or ".vbproj" or ".proj")
        {
            return ManifestKind.MsBuild;
        }

        if (name.Equals("Cargo.toml", StringComparison.OrdinalIgnoreCase))
        {
            return ManifestKind.Cargo;
        }

        if (name.Equals("package.json", StringComparison.OrdinalIgnoreCase))
        {
            return ManifestKind.PackageJson;
        }

        throw new FormatException($"vnr can't read or write versions in '{name}'. Supported: Directory.Build.props and other MSBuild files, Cargo.toml and package.json.");
    }

    /// <summary>Gets the line ending a text uses.</summary>
    /// <param name="text">The text.</param>
    /// <returns><c>\r\n</c> or <c>\n</c>.</returns>
    internal static string NewLineOf(string text) => text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    private static (string Text, Encoding Encoding) Update(string path, string version)
    {
        var (text, encoding) = Read(path);
        var updated = KindOf(path) switch
        {
            ManifestKind.MsBuild => MsBuildManifest.WriteVersion(text, version),
            ManifestKind.Cargo => CargoManifest.WriteVersion(text, version, path),
            _ => PackageJsonManifest.WriteVersion(text, version, path),
        };
        return (updated, encoding);
    }

    private static (string Text, Encoding Encoding) Read(string path)
    {
        if (!File.Exists(path))
        {
            throw new FormatException($"The manifest '{path}' doesn't exist.");
        }

        var bytes = File.ReadAllBytes(path);
        var hasBom = bytes is [0xEF, 0xBB, 0xBF, ..];
        var text = Encoding.UTF8.GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));
        return (text, new UTF8Encoding(hasBom));
    }
}
