// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ProtectedNamesLoader.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Versioneer.Domain.Names;
using YamlDotNet.RepresentationModel;

/// <summary>Reads <c>Versioneer.Server/protected-names.yaml</c> (plan §6.3) through YamlDotNet's node model, which uses no reflection and works under Native AOT.</summary>
public static class ProtectedNamesLoader
{
    /// <summary>The ecosystem key that applies to every ecosystem.</summary>
    public const string AllEcosystemsKey = "all";

    /// <summary>Loads and merges files.</summary>
    /// <param name="paths">The files.</param>
    /// <returns>The list.</returns>
    public static ProtectedNameList Load(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return new ProtectedNameList(paths.SelectMany(path => Parse(File.ReadAllText(path), path).Entries));
    }

    /// <summary>Parses the YAML of one file.</summary>
    /// <param name="yaml">The YAML.</param>
    /// <param name="source">The file name, for error messages.</param>
    /// <returns>The list.</returns>
    /// <exception cref="FormatException">A pattern or entry is invalid.</exception>
    public static ProtectedNameList Parse(string yaml, string source = "protected-names.yaml")
    {
        ArgumentNullException.ThrowIfNull(yaml);
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        var entries = new List<ProtectedName>();
        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root
            || !root.Children.TryGetValue(new YamlScalarNode("entries"), out var entriesNode))
        {
            return new ProtectedNameList(entries);
        }

        foreach (var entryNode in AsSequence(entriesNode, source, "entries"))
        {
            if (entryNode is not YamlMappingNode entry)
            {
                throw new FormatException($"{source}: each entry must be a mapping.");
            }

            var name = Scalar(entry, "name") ?? throw new FormatException($"{source}: an entry has no name.");
            var domains = Strings(entry, "domains", source);
            var githubOrgs = Strings(entry, "githubOrgs", source);
            if (domains.Count == 0 && githubOrgs.Count == 0)
            {
                throw new FormatException($"{source}: entry '{name}' needs domains, githubOrgs, or both.");
            }

            var patterns = new List<ClaimPattern>();
            if (entry.Children.TryGetValue(new YamlScalarNode("patterns"), out var patternsNode))
            {
                if (patternsNode is not YamlMappingNode byEcosystem)
                {
                    throw new FormatException($"{source}: entry '{name}': patterns must be keyed by ecosystem.");
                }

                foreach (var (ecosystemNode, valuesNode) in byEcosystem.Children)
                {
                    var ecosystem = ((YamlScalarNode)ecosystemNode).Value ?? string.Empty;
                    var key = ecosystem.Equals(AllEcosystemsKey, StringComparison.OrdinalIgnoreCase) ? ClaimPattern.AllEcosystems : ecosystem;
                    foreach (var value in AsSequence(valuesNode, source, $"{name}.{ecosystem}").Select(x => (x as YamlScalarNode)?.Value))
                    {
                        if (!ClaimPattern.TryCreate(key, value, out var pattern, out var error))
                        {
                            throw new FormatException($"{source}: entry '{name}', {ecosystem} pattern '{value}': {error}");
                        }

                        patterns.Add(pattern);
                    }
                }
            }

            entries.Add(new ProtectedName(name, domains, githubOrgs, patterns));
        }

        return new ProtectedNameList(entries);
    }

    private static string? Scalar(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? (value as YamlScalarNode)?.Value : null;

    private static List<string> Strings(YamlMappingNode node, string key, string source) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value)
            ? [.. AsSequence(value, source, key).Select(x => (x as YamlScalarNode)?.Value).OfType<string>()]
            : [];

    private static YamlSequenceNode AsSequence(YamlNode node, string source, string what) =>
        node as YamlSequenceNode ?? throw new FormatException($"{source}: '{what}' must be a list.");
}
