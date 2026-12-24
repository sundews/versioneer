// --------------------------------------------------------------------------------------------------------------------
// <copyright file="MarkerTrailers.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Versioneer.Client.Runs;

/// <summary>
/// The <c>Versioneer-*</c> trailers in the message of a pending marker, copied into the release tag that completes it:
/// which run reserved the version, from which release base, for which stage and with which bump.
/// </summary>
/// <param name="Run">The run, <c>&lt;host&gt;/&lt;repository&gt;/&lt;run id&gt;</c>, or <c>null</c> without a run identity.</param>
/// <param name="RunAttempt">The run's attempt, or <c>null</c> when the CI system gives none.</param>
/// <param name="BaseVersion">The release base, or <c>null</c> before the first release.</param>
/// <param name="BaseCommit">The release base's commit, or <c>null</c>.</param>
/// <param name="Stage">The stage, or <c>null</c>.</param>
/// <param name="Bump">The bump, e.g. <c>minor</c>, or <c>null</c>.</param>
internal sealed record MarkerTrailers(string? Run, int? RunAttempt, string? BaseVersion, string? BaseCommit, string? Stage, string? Bump)
{
    /// <summary>The trailer of the run.</summary>
    public const string RunKey = "Versioneer-Run";

    /// <summary>The trailer of the run's attempt.</summary>
    public const string RunAttemptKey = "Versioneer-Run-Attempt";

    /// <summary>The trailer of the release base: <c>&lt;version&gt; &lt;commit&gt;</c>, or <c>none</c>.</summary>
    public const string BaseKey = "Versioneer-Base";

    /// <summary>The trailer of the stage.</summary>
    public const string StageKey = "Versioneer-Stage";

    /// <summary>The trailer of the bump.</summary>
    public const string BumpKey = "Versioneer-Bump";

    /// <summary>The value of <see cref="BaseKey"/> without a release base.</summary>
    public const string NoBase = "none";

    private static readonly string[] Keys = [RunKey, RunAttemptKey, BaseKey, StageKey, BumpKey];

    private static readonly string[] SignatureStarts = ["-----BEGIN PGP SIGNATURE-----", "-----BEGIN SSH SIGNATURE-----", "-----BEGIN SIGNED MESSAGE-----"];

    /// <summary>Gets the subject of a pending marker's message.</summary>
    /// <param name="version">The version, normalized.</param>
    /// <returns>The subject, <c>vnr pending release &lt;version&gt;</c>.</returns>
    public static string MarkerSubject(string version) => $"vnr pending release {version}";

    /// <summary>Gets the trailers of a run: its run and attempt, with the rest to be filled in.</summary>
    /// <param name="run">The run identity, or <c>null</c>.</param>
    /// <param name="baseVersion">The release base, or <c>null</c>.</param>
    /// <param name="baseCommit">The release base's commit, or <c>null</c>.</param>
    /// <param name="stage">The stage.</param>
    /// <param name="bump">The bump.</param>
    /// <returns>The trailers.</returns>
    public static MarkerTrailers For(RunIdentity? run, string? baseVersion, string? baseCommit, string? stage, string? bump) =>
        new(run?.Run, run?.Attempt, baseVersion, baseCommit, stage, bump);

    /// <summary>
    /// Parses the trailers of a message: the <c>Key: value</c> lines of its last paragraph (after a subject), with
    /// unknown keys ignored, <c>\r\n</c> read as <c>\n</c> and a signature block after the message left out.
    /// </summary>
    /// <param name="message">The message, e.g. a tag's <c>%(contents)</c>.</param>
    /// <returns>The trailers, or <c>null</c> when the message has no trailer paragraph with a <c>Versioneer-*</c> trailer.</returns>
    public static MarkerTrailers? Parse(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return null;
        }

        var text = Git.NormalizeNewLines(message).Replace('\r', '\n');
        foreach (var start in SignatureStarts)
        {
            var index = text.IndexOf(start, StringComparison.Ordinal);
            if (index >= 0 && (index == 0 || text[index - 1] == '\n'))
            {
                text = text[..index];
            }
        }

        var lines = text.Split('\n');
        var end = lines.Length;
        while (end > 0 && lines[end - 1].Trim().Length == 0)
        {
            end--;
        }

        var first = end;
        while (first > 0 && lines[first - 1].Trim().Length > 0)
        {
            first--;
        }

        // The trailers are a paragraph of their own after the subject: a message of one paragraph has none.
        if (first == 0)
        {
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = first; i < end; i++)
        {
            var colon = lines[i].IndexOf(':', StringComparison.Ordinal);
            var key = colon > 0 ? lines[i][..colon].Trim() : string.Empty;
            if (Array.Exists(Keys, x => x.Equals(key, StringComparison.OrdinalIgnoreCase)))
            {
                values.TryAdd(key, lines[i][(colon + 1)..].Trim());
            }
        }

        if (values.Count == 0)
        {
            return null;
        }

        string? Value(string key) => values.TryGetValue(key, out var value) && value.Length > 0 ? value : null;
        var baseValue = Value(BaseKey);
        var attempt = Value(RunAttemptKey);
        var run = Value(RunKey);
        var stage = Value(StageKey);
        var bump = Value(BumpKey);
        string? baseVersion = null, baseCommit = null;
        if (baseValue != null && !baseValue.Equals(NoBase, StringComparison.OrdinalIgnoreCase))
        {
            var parts = baseValue.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            baseVersion = parts[0];
            baseCommit = parts.Length > 1 ? parts[1] : null;
        }

        var runAttempt = int.TryParse(attempt, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1 ? number : (int?)null;
        return new MarkerTrailers(run, runAttempt, baseVersion, baseCommit, stage, bump);
    }

    /// <summary>
    /// Formats a message: the subject, a blank line, then one <c>Key: value</c> line per trailer, ending with a line
    /// feed. <see cref="BaseKey"/> is always written (<c>none</c> without a base); the others only when they have a
    /// value, so a run without an attempt gets no <see cref="RunAttemptKey"/>.
    /// </summary>
    /// <param name="subject">The subject, e.g. <see cref="MarkerSubject"/>.</param>
    /// <returns>The message, with <c>\n</c> line endings.</returns>
    /// <exception cref="ArgumentException">The subject or a value spans lines.</exception>
    public string Format(string subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var builder = new StringBuilder();
        builder.Append(SingleLine(subject, nameof(subject))).Append("\n\n");
        Append(builder, RunKey, this.Run);
        Append(builder, RunAttemptKey, this.RunAttempt?.ToString(CultureInfo.InvariantCulture));
        Append(builder, BaseKey, this.BaseVersion == null ? NoBase : this.BaseCommit == null ? this.BaseVersion : $"{this.BaseVersion} {this.BaseCommit}");
        Append(builder, StageKey, this.Stage);
        Append(builder, BumpKey, this.Bump);
        return builder.ToString();
    }

    private static void Append(StringBuilder builder, string key, string? value)
    {
        if (value != null)
        {
            builder.Append(key).Append(": ").Append(SingleLine(value, key)).Append('\n');
        }
    }

    private static string SingleLine(string value, string name)
    {
        foreach (var character in value)
        {
            if (char.IsControl(character))
            {
                throw new ArgumentException($"The {name} '{value}' must be a single line without control characters.", name);
            }
        }

        return value.Trim();
    }
}
