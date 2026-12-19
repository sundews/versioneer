// --------------------------------------------------------------------------------------------------------------------
// <copyright file="NamedFormat.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

/// <summary>
/// Formats strings with named placeholders such as <c>{Stage}</c> or <c>{DateTimeValue:yyyyMMdd}</c>. Behaves like
/// Sundew.Base's <c>NamedFormatString</c> as SPP uses it: names are case-sensitive, a placeholder may carry an alignment
/// and a format (<c>{Name,5:x}</c>), <c>{{</c> and <c>}}</c> are escapes, and numeric placeholders refer to the names by
/// position. Formatting uses the invariant culture. <c>vnr</c> also formats its spt-compatible outputs with it.
/// </summary>
public static class NamedFormat
{
    /// <summary>Formats <paramref name="format"/>.</summary>
    /// <param name="format">The format string.</param>
    /// <param name="names">The placeholder names, in the order of <paramref name="values"/>.</param>
    /// <param name="values">The values.</param>
    /// <param name="result">The formatted string.</param>
    /// <returns><c>false</c> if the format contains an unknown name or is malformed.</returns>
    public static bool TryFormat(string format, ReadOnlySpan<string> names, object?[] values, [NotNullWhen(true)] out string? result)
    {
        if (!TryConvertToIndexed(format, names, out var indexedFormat))
        {
            result = null;
            return false;
        }

        try
        {
            result = string.Format(CultureInfo.InvariantCulture, indexedFormat, values);
            return true;
        }
        catch (FormatException)
        {
            result = null;
            return false;
        }
    }

    private static bool TryConvertToIndexed(string format, ReadOnlySpan<string> names, [NotNullWhen(true)] out string? indexedFormat)
    {
        var builder = new StringBuilder(format.Length);
        var position = 0;
        while (position < format.Length)
        {
            var character = format[position];
            if (character == '{' && position + 1 < format.Length && format[position + 1] == '{')
            {
                builder.Append("{{");
                position += 2;
                continue;
            }

            if (character != '{')
            {
                builder.Append(character);
                position++;
                continue;
            }

            var end = format.IndexOf('}', position + 1);
            if (end < 0)
            {
                indexedFormat = null;
                return false;
            }

            var placeholder = format.AsSpan(position + 1, end - position - 1);
            var nameLength = placeholder.IndexOfAny(',', ':');
            var name = nameLength < 0 ? placeholder : placeholder[..nameLength];
            var suffix = nameLength < 0 ? ReadOnlySpan<char>.Empty : placeholder[nameLength..];
            var index = IndexOf(names, name);
            if (index < 0)
            {
                if (!int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out index) || index >= names.Length)
                {
                    indexedFormat = null;
                    return false;
                }
            }

            builder.Append('{').Append(index.ToString(CultureInfo.InvariantCulture)).Append(suffix).Append('}');
            position = end + 1;
        }

        indexedFormat = builder.ToString();
        return true;
    }

    private static int IndexOf(ReadOnlySpan<string> names, ReadOnlySpan<char> name)
    {
        for (var i = 0; i < names.Length; i++)
        {
            if (name.SequenceEqual(names[i]))
            {
                return i;
            }
        }

        return -1;
    }
}
