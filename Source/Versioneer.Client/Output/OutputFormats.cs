// --------------------------------------------------------------------------------------------------------------------
// <copyright file="OutputFormats.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Output;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using NuGet.Versioning;
using Versioneer.Domain.Versioning;

/// <summary>
/// spt-compatible output formats (<c>-o</c>/<c>--output-formats</c> and <c>--output-file</c>): a format is written to
/// standard output, or appended to a file with <c>&gt;file|format</c>, or to <c>--output-file</c> with <c>&gt;|format</c>,
/// e.g. <c>&gt;|version={Version}{NL}</c> with <c>--output-file $GITHUB_OUTPUT</c>. The names spt also has mean the same.
/// </summary>
internal static class OutputFormats
{
    /// <summary>The names a format can use.</summary>
    public static readonly string[] Names =
    [
        "PackageId", "Package", "Ecosystem", "Version", "FullVersion", "Stage", "IsStable", "Line", "Scheme", "Bump", "Metadata",
        "VersionMajor", "VersionMinor", "VersionPatch", "VersionRevision", "VersionRelease", "Allocated", "Reused", "LineMoved", "Hotfix", "DQ", "NL",
    ];

    /// <summary>The names a format of <c>vnr prepare</c> can use (ADR 0022).</summary>
    public static readonly string[] PrepareNames = ["Lease", "BaseVersion", "BaseCommit", "BaseSource", "Hotfix", "Stage", "IsStable", "Package", "PackageId", "Ecosystem", "DQ", "NL"];

    private static readonly Regex Redirect = new(@"^(?:>(?<FilePath>[^\|]+)?\|)(?<Format>.*)$", RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>Writes the formats.</summary>
    /// <param name="formats">The formats.</param>
    /// <param name="outputFile">The file for <c>&gt;|format</c>.</param>
    /// <param name="output">The values.</param>
    /// <param name="standardOutput">Standard output.</param>
    /// <exception cref="FormatException">A format is invalid or uses an unknown name.</exception>
    public static void Write(IReadOnlyList<string> formats, string? outputFile, VersionOutput output, TextWriter standardOutput) =>
        Write(formats, outputFile, Names, Values(output), standardOutput);

    /// <summary>Writes the formats with other names than a version's, e.g. <see cref="PrepareNames"/>.</summary>
    /// <param name="formats">The formats.</param>
    /// <param name="outputFile">The file for <c>&gt;|format</c>.</param>
    /// <param name="names">The names.</param>
    /// <param name="values">The values, in the order of the names.</param>
    /// <param name="standardOutput">Standard output.</param>
    /// <exception cref="FormatException">A format is invalid or uses an unknown name.</exception>
    public static void Write(IReadOnlyList<string> formats, string? outputFile, string[] names, object?[] values, TextWriter standardOutput)
    {
        ArgumentNullException.ThrowIfNull(formats);
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(standardOutput);
        foreach (var format in formats)
        {
            var match = Redirect.Match(format);
            var text = Format(match.Success ? match.Groups["Format"].Value : format, names, values);
            if (!match.Success)
            {
                standardOutput.Write(text);
                continue;
            }

            var path = match.Groups["FilePath"] is { Success: true, Length: > 0 } file ? file.Value : outputFile;
            if (string.IsNullOrEmpty(path))
            {
                throw new FormatException($"The output format '{format}' writes to --output-file, which isn't set.");
            }

            File.AppendAllText(path, text, Utf8);
        }
    }

    /// <summary>Formats one format.</summary>
    /// <param name="format">The format.</param>
    /// <param name="values">The values, in the order of <see cref="Names"/>.</param>
    /// <returns>The text.</returns>
    /// <exception cref="FormatException">The format is invalid or uses an unknown name.</exception>
    public static string Format(string format, object?[] values) => Format(format, Names, values);

    /// <summary>Formats one format with the given names.</summary>
    /// <param name="format">The format.</param>
    /// <param name="names">The names.</param>
    /// <param name="values">The values, in the order of the names.</param>
    /// <returns>The text.</returns>
    /// <exception cref="FormatException">The format is invalid or uses an unknown name.</exception>
    public static string Format(string format, string[] names, object?[] values)
    {
        ArgumentNullException.ThrowIfNull(format);
        ArgumentNullException.ThrowIfNull(names);
        return NamedFormat.TryFormat(format, names, values, out var text)
            ? text
            : throw new FormatException($"The output format '{format}' is invalid. Known names: {string.Join(", ", names)}.");
    }

    /// <summary>Gets the values of a version, in the order of <see cref="Names"/>.</summary>
    /// <param name="output">The version.</param>
    /// <returns>The values.</returns>
    public static object?[] Values(VersionOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var parsed = NuGetVersion.TryParse(output.FullVersion, out var version) ? version : null;
        var plus = output.FullVersion.IndexOf('+', StringComparison.Ordinal);
        return
        [
            output.Name,
            $"{output.Ecosystem}/{output.Name}",
            output.Ecosystem,
            output.Version,
            output.FullVersion,
            output.Stage ?? string.Empty,
            Bool(output.IsStable),
            output.Line,
            output.Scheme,
            output.Bump,
            plus < 0 ? string.Empty : output.FullVersion[(plus + 1)..],
            parsed?.Major,
            parsed?.Minor,
            parsed?.Patch,
            parsed?.Revision,
            parsed?.Release ?? string.Empty,
            Bool(output.Allocated),
            Bool(output.Reused),
            Bool(output.LineMoved),
            Bool(output.Hotfix),
            "\"",
            Environment.NewLine,
        ];
    }

    private static string Bool(bool value) => value ? "true" : "false";
}

/// <summary>The values an output format can use.</summary>
/// <param name="Ecosystem">The ecosystem.</param>
/// <param name="Name">The package name.</param>
/// <param name="Version">The version without metadata.</param>
/// <param name="FullVersion">The version with metadata.</param>
/// <param name="Stage">The stage.</param>
/// <param name="IsStable">Whether the build is stable.</param>
/// <param name="Line">The version's line.</param>
/// <param name="Scheme">The package's scheme.</param>
/// <param name="Bump">The bump that was asked for, or <c>none</c>.</param>
/// <param name="Allocated">Whether the version was allocated.</param>
/// <param name="Reused">Whether an earlier attempt of the run already got it.</param>
/// <param name="LineMoved">Whether the line moved.</param>
/// <param name="Hotfix">Whether the version is a hotfix of the lease's release base (ADR 0023).</param>
internal sealed record VersionOutput(
    string Ecosystem,
    string Name,
    string Version,
    string FullVersion,
    string? Stage,
    bool IsStable,
    string Line,
    string Scheme,
    string Bump,
    bool Allocated,
    bool Reused,
    bool LineMoved,
    bool Hotfix = false);
