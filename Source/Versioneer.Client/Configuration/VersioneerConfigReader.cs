// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersioneerConfigReader.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Configuration;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Versioneer.Client.ReleaseStore;
using Versioneer.Domain.Versioning;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

/// <summary>Reads <c>versioneer.yml</c> through YamlDotNet's node model, which works under Native AOT.</summary>
internal static class VersioneerConfigReader
{
    /// <summary>The file name looked for.</summary>
    public const string FileName = "versioneer.yml";

    private static readonly string[] Keys = ["server", "package", "scheme", "base", "stages", "bump", "write", "patchStep", "remote", "markerPrefix", "tagPattern"];
    private static readonly string[] StageKeys = ["match", "prerelease", "stable", "prefix", "postfix", "metadata", "metadataFormat"];
    private static readonly string[] BumpNames = ["major", "minor", "patch"];

    /// <summary>Finds <c>versioneer.yml</c> in a folder or above it, stopping at the git root.</summary>
    /// <param name="startDirectory">The folder to start in.</param>
    /// <returns>The path, or <c>null</c>.</returns>
    public static string? Find(string startDirectory)
    {
        for (var directory = new DirectoryInfo(startDirectory); directory != null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, FileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            if (Directory.Exists(Path.Combine(directory.FullName, ".git")) || File.Exists(Path.Combine(directory.FullName, ".git")))
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>Loads a file.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The configuration.</returns>
    /// <exception cref="FormatException">The file is invalid.</exception>
    public static VersioneerConfig Load(string path) => Parse(File.ReadAllText(path), path);

    /// <summary>Parses the YAML of a file.</summary>
    /// <param name="yaml">The YAML.</param>
    /// <param name="path">The file, for error messages and relative paths.</param>
    /// <returns>The configuration.</returns>
    /// <exception cref="FormatException">The YAML is invalid.</exception>
    public static VersioneerConfig Parse(string yaml, string? path)
    {
        var source = path == null ? FileName : Path.GetFileName(path);
        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(yaml));
        }
        catch (YamlException exception)
        {
            throw new FormatException($"{source}: {exception.Message}", exception);
        }

        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is YamlScalarNode { Value: null or "" })
        {
            return VersioneerConfig.Empty with { Path = path };
        }

        if (stream.Documents[0].RootNode is not YamlMappingNode root)
        {
            throw new FormatException($"{source}: the file must be a mapping.");
        }

        YamlNodes.CheckKeys(root, Keys, source, string.Empty);
        var scheme = YamlNodes.Scalar(root, "scheme", source);
        return new VersioneerConfig(
            path,
            YamlNodes.Scalar(root, "server", source),
            YamlNodes.Scalar(root, "package", source),
            scheme,
            ReadBase(root, source),
            ReadStages(root, source),
            ReadBump(root, source),
            YamlNodes.Strings(root, "write", source),
            ReadPatchStep(root, scheme, source),
            Checked(root, "remote", source, ReleaseNaming.CheckRemote),
            Checked(root, "markerPrefix", source, ReleaseNaming.CheckMarkerPrefix),
            Checked(root, "tagPattern", source, x => ReleaseNaming.TagPrefixOf(x) + "*"));
    }

    /// <summary>
    /// Reads <c>patchStep</c>: 1, 10 or 100 (ADR 0023), and above 1 only with the scheme three-part or no scheme.
    /// </summary>
    private static int ReadPatchStep(YamlMappingNode root, string? scheme, string source)
    {
        var value = YamlNodes.Scalar(root, "patchStep", source);
        if (value == null)
        {
            return PatchSteps.Default;
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var step) || !PatchSteps.IsValid(step))
        {
            throw new FormatException($"{source}: patchStep must be 1, 10 or 100; {value} isn't.");
        }

        if (step != PatchSteps.Default && scheme != null && (!VersioningScheme.TryParse(scheme, out var parsed, out _) || parsed.Kind != SchemeKind.ThreePart))
        {
            throw new FormatException($"{source}: patchStep {value} leaves room for hotfixes, which only the scheme {VersioningScheme.ThreePartName} has; the scheme is {scheme}. Set patchStep to 1, or remove it.");
        }

        return step;
    }

    /// <summary>Reads a single value and checks it, naming the file and the setting when it is invalid.</summary>
    private static string? Checked(YamlMappingNode root, string key, string source, Func<string, string> check)
    {
        var value = YamlNodes.Scalar(root, key, source);
        try
        {
            return value == null ? null : check(value);
        }
        catch (FormatException exception)
        {
            throw new FormatException($"{source}: {key}: {exception.Message}", exception);
        }
    }

    private static BaseSetting? ReadBase(YamlMappingNode root, string source)
    {
        if (!root.Children.TryGetValue(new YamlScalarNode("base"), out var node))
        {
            return null;
        }

        if (node is YamlScalarNode scalar)
        {
            return string.IsNullOrEmpty(scalar.Value) ? null : new BaseSetting(scalar.Value, null);
        }

        if (node is YamlMappingNode mapping)
        {
            YamlNodes.CheckKeys(mapping, ["from"], source, "base.");
            return new BaseSetting(null, YamlNodes.Scalar(mapping, "from", source) ?? throw new FormatException($"{source}: 'base' needs 'from'."));
        }

        throw new FormatException($"{source}: 'base' must be a version, e.g. \"1.2\", or {{ from: <manifest> }}.");
    }

    private static List<StageConfig> ReadStages(YamlMappingNode root, string source)
    {
        var stages = new List<StageConfig>();
        if (!root.Children.TryGetValue(new YamlScalarNode("stages"), out var node))
        {
            return stages;
        }

        if (node is not YamlMappingNode byName)
        {
            throw new FormatException($"{source}: 'stages' must map stage names to settings.");
        }

        foreach (var (nameNode, valueNode) in byName.Children)
        {
            var name = ((YamlScalarNode)nameNode).Value ?? string.Empty;
            if (valueNode is YamlScalarNode { Value: null or "" })
            {
                stages.Add(new StageConfig(name, null, null, null, null, null, null, null));
                continue;
            }

            if (valueNode is not YamlMappingNode stage)
            {
                throw new FormatException($"{source}: stage '{name}' must be a mapping, e.g. {{ match: \"refs/heads/main\" }}.");
            }

            YamlNodes.CheckKeys(stage, StageKeys, source, $"stages.{name}.");
            var stable = YamlNodes.Scalar(stage, "stable", source);
            stages.Add(new StageConfig(
                name,
                YamlNodes.Scalar(stage, "match", source),
                YamlNodes.Scalar(stage, "prerelease", source),
                stable == null ? null : ParseBool(stable, source, $"stages.{name}.stable"),
                YamlNodes.Scalar(stage, "prefix", source),
                YamlNodes.Scalar(stage, "postfix", source),
                YamlNodes.Scalar(stage, "metadata", source),
                YamlNodes.Scalar(stage, "metadataFormat", source)));
        }

        return stages;
    }

    private static BumpConfig? ReadBump(YamlMappingNode root, string source)
    {
        if (!root.Children.TryGetValue(new YamlScalarNode("bump"), out var node))
        {
            return null;
        }

        if (node is not YamlMappingNode bump)
        {
            throw new FormatException($"{source}: 'bump' must be a mapping with 'commitMessage' and/or 'input'. A bump is taken from the run, never fixed in the file (plan §3.3).");
        }

        YamlNodes.CheckKeys(bump, ["commitMessage", "input"], source, "bump.");
        var regexes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (bump.Children.TryGetValue(new YamlScalarNode("commitMessage"), out var messageNode))
        {
            if (messageNode is not YamlMappingNode byBump)
            {
                throw new FormatException($"{source}: 'bump.commitMessage' must map major, minor or patch to a regex.");
            }

            YamlNodes.CheckKeys(byBump, BumpNames, source, "bump.commitMessage.");
            foreach (var (keyNode, valueNode) in byBump.Children)
            {
                regexes[((YamlScalarNode)keyNode).Value!] = (valueNode as YamlScalarNode)?.Value ?? throw new FormatException($"{source}: 'bump.commitMessage' values must be regexes.");
            }
        }

        return new BumpConfig(regexes, YamlNodes.Scalar(bump, "input", source));
    }

    private static bool ParseBool(string value, string source, string key) => value switch
    {
        "true" or "True" or "yes" => true,
        "false" or "False" or "no" => false,
        _ => throw new FormatException($"{source}: '{key}' must be true or false."),
    };
}
