// --------------------------------------------------------------------------------------------------------------------
// <copyright file="YamlNodes.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Configuration;

using System;
using System.Collections.Generic;
using System.Linq;
using YamlDotNet.RepresentationModel;

/// <summary>Reads values from YamlDotNet's node model, with errors that name the file and the setting.</summary>
internal static class YamlNodes
{
    /// <summary>Fails on keys that aren't allowed.</summary>
    /// <param name="node">The mapping.</param>
    /// <param name="allowed">The allowed keys.</param>
    /// <param name="source">The file name, for messages.</param>
    /// <param name="prefix">The mapping's path, for messages, e.g. <c>stages.main.</c>.</param>
    /// <exception cref="FormatException">A key isn't allowed.</exception>
    public static void CheckKeys(YamlMappingNode node, IReadOnlyCollection<string> allowed, string source, string prefix)
    {
        foreach (var key in node.Children.Keys.Select(x => (x as YamlScalarNode)?.Value))
        {
            if (key == null || !allowed.Contains(key))
            {
                throw new FormatException($"{source}: unknown setting '{prefix}{key}'. Known: {string.Join(", ", allowed)}.");
            }
        }
    }

    /// <summary>Gets a single value.</summary>
    /// <param name="node">The mapping.</param>
    /// <param name="key">The key.</param>
    /// <param name="source">The file name, for messages.</param>
    /// <returns>The value, or <c>null</c> when it is missing or empty.</returns>
    /// <exception cref="FormatException">The value isn't a scalar.</exception>
    public static string? Scalar(YamlMappingNode node, string key, string source)
    {
        if (!node.Children.TryGetValue(new YamlScalarNode(key), out var value))
        {
            return null;
        }

        return value is YamlScalarNode scalar
            ? string.IsNullOrEmpty(scalar.Value) ? null : scalar.Value
            : throw new FormatException($"{source}: '{key}' must be a single value.");
    }

    /// <summary>Gets a value or a list of values.</summary>
    /// <param name="node">The mapping.</param>
    /// <param name="key">The key.</param>
    /// <param name="source">The file name, for messages.</param>
    /// <returns>The values; empty when missing.</returns>
    /// <exception cref="FormatException">The value isn't a scalar or a list.</exception>
    public static List<string> Strings(YamlMappingNode node, string key, string source)
    {
        if (!node.Children.TryGetValue(new YamlScalarNode(key), out var value))
        {
            return [];
        }

        return value switch
        {
            YamlScalarNode scalar => string.IsNullOrEmpty(scalar.Value) ? [] : [scalar.Value],
            YamlSequenceNode sequence => [.. sequence.Select(x => (x as YamlScalarNode)?.Value).OfType<string>()],
            _ => throw new FormatException($"{source}: '{key}' must be a list."),
        };
    }
}
