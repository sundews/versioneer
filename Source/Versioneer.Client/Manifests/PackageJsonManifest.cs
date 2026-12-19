// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PackageJsonManifest.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Manifests;

using System;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

/// <summary>
/// The top-level <c>version</c> in <c>package.json</c>, like <c>npm version &lt;v&gt; --no-git-tag-version</c>. Only the
/// value is replaced, so the rest of the file is untouched; a missing <c>version</c> is added after <c>name</c>.
/// </summary>
internal static class PackageJsonManifest
{
    /// <summary>Reads the version.</summary>
    /// <param name="text">The file's text.</param>
    /// <param name="path">The file, for errors.</param>
    /// <returns>The version, or <c>null</c>.</returns>
    /// <exception cref="FormatException">The file isn't valid JSON.</exception>
    public static string? ReadVersion(string text, string path)
    {
        var (version, _, _) = Scan(text, path);
        return version?.Value;
    }

    /// <summary>Writes the version.</summary>
    /// <param name="text">The file's text.</param>
    /// <param name="version">The version.</param>
    /// <param name="path">The file, for errors.</param>
    /// <returns>The new text.</returns>
    /// <exception cref="FormatException">The file isn't a JSON object.</exception>
    public static string WriteVersion(string text, string version, string path)
    {
        var (existing, name, objectStart) = Scan(text, path);
        var value = $"\"{JsonEncodedText.Encode(version, JavaScriptEncoder.UnsafeRelaxedJsonEscaping)}\"";
        if (existing is { } found)
        {
            return string.Concat(text.AsSpan(0, found.Start), value, text.AsSpan(found.End));
        }

        var newLine = Manifests.NewLineOf(text);
        if (name is { } after)
        {
            var lineStart = text.LastIndexOf('\n', after.PropertyStart) + 1;
            var indent = text[lineStart..after.PropertyStart];
            indent = string.IsNullOrWhiteSpace(indent) ? indent : "  ";
            return text.Insert(after.End, $",{newLine}{indent}\"version\": {value}");
        }

        return text.Insert(objectStart + 1, $"{newLine}  \"version\": {value},");
    }

    private static ((int Start, int End, string Value)? Version, (int PropertyStart, int End)? Name, int ObjectStart) Scan(string text, string path)
    {
        // Offsets from Utf8JsonReader are in UTF-8 bytes; map them back to the string through the encoded prefix.
        var bytes = Encoding.UTF8.GetBytes(text);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        (int, int, string)? version = null;
        (int, int)? name = null;
        var objectStart = -1;
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.StartObject && reader.CurrentDepth == 0)
                {
                    objectStart = CharIndex(bytes, (int)reader.TokenStartIndex);
                    continue;
                }

                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1)
                {
                    continue;
                }

                var property = reader.GetString();
                var propertyStart = CharIndex(bytes, (int)reader.TokenStartIndex);
                reader.Read();
                if (property is "version" or "name" && reader.TokenType == JsonTokenType.String)
                {
                    var start = CharIndex(bytes, (int)reader.TokenStartIndex);
                    var end = CharIndex(bytes, (int)reader.BytesConsumed);
                    if (property == "version")
                    {
                        version = (start, end, reader.GetString()!);
                    }
                    else
                    {
                        name = (propertyStart, end);
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
        }
        catch (JsonException exception)
        {
            throw new FormatException($"{path} isn't valid JSON: {exception.Message}", exception);
        }

        return objectStart < 0 ? throw new FormatException($"{path} isn't a JSON object.") : (version, name, objectStart);
    }

    private static int CharIndex(byte[] bytes, int byteIndex) => Encoding.UTF8.GetCharCount(bytes, 0, byteIndex);
}
