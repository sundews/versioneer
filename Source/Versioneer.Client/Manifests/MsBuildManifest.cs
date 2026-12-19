// --------------------------------------------------------------------------------------------------------------------
// <copyright file="MsBuildManifest.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Manifests;

using System;
using System.Net;
using System.Text.RegularExpressions;

/// <summary>
/// The <c>Version</c> property of an MSBuild file. Writing sets every <c>&lt;Version&gt;</c>, or adds one to the first
/// <c>PropertyGroup</c> without a condition. Reading takes <c>Version</c>, else <c>VersionPrefix</c>.
/// </summary>
internal static class MsBuildManifest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);
    private static readonly Regex VersionElement = new(@"(?<Open><Version(?:\s[^>]*)?>)(?<Value>[^<]*)(?<Close></Version>)", RegexOptions.CultureInvariant, Timeout);
    private static readonly Regex PrefixElement = new(@"<VersionPrefix(?:\s[^>]*)?>(?<Value>[^<]*)</VersionPrefix>", RegexOptions.CultureInvariant, Timeout);
    private static readonly Regex PlainPropertyGroup = new(@"<PropertyGroup\s*>(?<Body>.*?)(?<Indent>[ \t]*)</PropertyGroup>", RegexOptions.Singleline | RegexOptions.CultureInvariant, Timeout);
    private static readonly Regex ProjectEnd = new(@"(?<Indent>[ \t]*)</Project>", RegexOptions.CultureInvariant | RegexOptions.RightToLeft, Timeout);
    private static readonly Regex FirstChildIndent = new(@"\n(?<Indent>[ \t]+)<", RegexOptions.CultureInvariant, Timeout);

    /// <summary>Reads the version.</summary>
    /// <param name="text">The file's text.</param>
    /// <param name="path">The file, for errors.</param>
    /// <returns>The version, or <c>null</c>.</returns>
    /// <exception cref="FormatException">The version uses MSBuild properties.</exception>
    public static string? ReadVersion(string text, string path)
    {
        var match = VersionElement.Match(text);
        var value = match.Success ? match.Groups["Value"].Value : PrefixElement.Match(text) is { Success: true } prefix ? prefix.Groups["Value"].Value : null;
        if (value == null)
        {
            return null;
        }

        value = WebUtility.HtmlDecode(value.Trim());
        return value.Contains("$(", StringComparison.Ordinal)
            ? throw new FormatException($"{path}: the version '{value}' uses MSBuild properties, which vnr doesn't evaluate. Set base to a version instead.")
            : value.Length == 0 ? null : value;
    }

    /// <summary>Writes the version.</summary>
    /// <param name="text">The file's text.</param>
    /// <param name="version">The version.</param>
    /// <returns>The new text.</returns>
    public static string WriteVersion(string text, string version)
    {
        var escaped = WebUtility.HtmlEncode(version);
        if (VersionElement.IsMatch(text))
        {
            return VersionElement.Replace(text, match => match.Groups["Open"].Value + escaped + match.Groups["Close"].Value);
        }

        var newLine = Manifests.NewLineOf(text);
        var group = PlainPropertyGroup.Match(text);
        if (group.Success)
        {
            var body = group.Groups["Body"];
            var closingIndent = group.Groups["Indent"].Value;
            var indent = FirstChildIndent.Match(body.Value) is { Success: true } child ? child.Groups["Indent"].Value : closingIndent + "  ";
            var insertAt = group.Groups["Indent"].Index;
            var separator = body.Value.EndsWith('\n') ? string.Empty : newLine;
            return text.Insert(insertAt, $"{separator}{indent}<Version>{escaped}</Version>{newLine}");
        }

        var end = ProjectEnd.Match(text);
        if (!end.Success)
        {
            throw new FormatException("The MSBuild file has no </Project>.");
        }

        var projectIndent = end.Groups["Indent"].Value + "  ";
        return text.Insert(end.Index, $"{projectIndent}<PropertyGroup>{newLine}{projectIndent}  <Version>{escaped}</Version>{newLine}{projectIndent}</PropertyGroup>{newLine}");
    }
}
