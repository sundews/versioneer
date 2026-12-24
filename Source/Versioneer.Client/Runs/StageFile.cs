// --------------------------------------------------------------------------------------------------------------------
// <copyright file="StageFile.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Runs;

using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The stage file <c>spt stage --stage-file</c> writes: the stage spt matched before restore, without a version. Only
/// the fields <c>vnr prepare</c> and <c>vnr conclude</c> use with <c>--stage-file</c> are read; the feeds, push sources and properties in the file are
/// ignored, like any other field.
/// </summary>
/// <param name="Schema">The file's schema; <see cref="CurrentSchema"/> is the one this vnr reads.</param>
/// <param name="Stage">spt's stage, e.g. <c>development</c>.</param>
/// <param name="VersionStage">The stage's name in versions, e.g. <c>dev</c>; may be empty.</param>
/// <param name="BuildPromotion">How spt promoted the build, e.g. <c>none</c>.</param>
/// <param name="IsStable">Whether spt builds a stable version for the stage.</param>
/// <param name="Prefix">The regex's <c>Prefix</c> group, as matched.</param>
/// <param name="Postfix">The regex's <c>Postfix</c> group, as matched.</param>
/// <param name="HotfixBranch">
/// Whether the stage's regex matched with its <c>Hotfix</c> group (ADR 0023): the build is on a hotfix branch, where a
/// blank <c>--hotfix</c> looks for a hotfix. <c>false</c> when absent; the schema stays 1, since older readers ignore it.
/// </param>
internal sealed record StageFile(int? Schema, string? Stage, string? VersionStage, string? BuildPromotion, bool? IsStable, string? Prefix, string? Postfix, bool HotfixBranch = false)
{
    /// <summary>The schema this vnr reads.</summary>
    public const int CurrentSchema = 1;

    /// <summary>Gets the name of an ad-hoc stage: the version stage, else the stage.</summary>
    public string Name => string.IsNullOrEmpty(this.VersionStage) ? this.Stage! : this.VersionStage;

    /// <summary>Reads and checks a stage file.</summary>
    /// <param name="path">The full path.</param>
    /// <param name="displayPath">The path as the user gave it, for messages.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The stage file.</returns>
    /// <exception cref="FormatException">The file is missing, unreadable, not JSON, of another schema or names no stage.</exception>
    public static async Task<StageFile> ReadAsync(string path, string displayPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            throw new FormatException($"The stage file '{displayPath}' doesn't exist. spt stage writes it with --stage-file <path>.");
        }

        string text;
        try
        {
            text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FormatException($"The stage file '{displayPath}' can't be read: {exception.Message}", exception);
        }

        StageFile? file;
        try
        {
            file = JsonSerializer.Deserialize(text, StageFileJsonContext.Default.StageFile);
        }
        catch (JsonException exception)
        {
            throw new FormatException($"The stage file '{displayPath}' isn't a valid stage file: {exception.Message}", exception);
        }

        if (file == null)
        {
            throw new FormatException($"The stage file '{displayPath}' isn't a valid stage file: it holds no JSON object.");
        }

        if (file.Schema != CurrentSchema)
        {
            throw new FormatException(file.Schema == null
                ? $"The stage file '{displayPath}' has no schema. vnr reads schema {CurrentSchema}, written by spt stage --stage-file."
                : $"The stage file '{displayPath}' has schema {file.Schema}, but vnr reads schema {CurrentSchema}. Use an spt and a vnr that match.");
        }

        if (string.IsNullOrEmpty(file.Stage) && string.IsNullOrEmpty(file.VersionStage))
        {
            throw new FormatException($"The stage file '{displayPath}' names no stage: it needs stage or versionStage.");
        }

        return file;
    }
}

/// <summary>Source-generated JSON for the stage file (no reflection, for Native AOT): camelCase, as spt writes it.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(StageFile))]
internal sealed partial class StageFileJsonContext : JsonSerializerContext
{
}
