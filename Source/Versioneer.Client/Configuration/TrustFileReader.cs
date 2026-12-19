// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TrustFileReader.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Configuration;

using System;
using System.Collections.Generic;
using System.IO;
using Versioneer.Client.Api;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

/// <summary>
/// Reads a trust policy file for <c>vnr trust apply</c> (plan §7.1): the policies of one package or prefix.
/// <code>
/// account: sundews                 # or --account
/// package: nuget/Sundew*
/// policies:
///   - name: github-release
///     issuer: github
///     match:
///       repository: sundews/Sundew.Packaging   # or sundews/*
///       workflow: .github/workflows/dotnet.yml # one value or a list; ref and environment too
///       ref: ["refs/heads/release/*", "refs/tags/release"]
///     allow: [stable, prerelease, bump]
/// </code>
/// </summary>
internal static class TrustFileReader
{
    private static readonly string[] Keys = ["account", "package", "policies"];
    private static readonly string[] PolicyKeys = ["name", "issuer", "match", "allow"];
    private static readonly string[] MatchKeys = ["repository", "repositoryId", "ownerId", "workflow", "ref", "environment"];

    /// <summary>Loads a file.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The file's content.</returns>
    /// <exception cref="FormatException">The file is invalid.</exception>
    public static TrustFile Load(string path) => Parse(File.ReadAllText(path), Path.GetFileName(path));

    /// <summary>Parses the YAML of a file.</summary>
    /// <param name="yaml">The YAML.</param>
    /// <param name="source">The file name, for messages.</param>
    /// <returns>The file's content.</returns>
    /// <exception cref="FormatException">The YAML is invalid.</exception>
    public static TrustFile Parse(string yaml, string source)
    {
        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(yaml));
        }
        catch (YamlException exception)
        {
            throw new FormatException($"{source}: {exception.Message}", exception);
        }

        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
        {
            throw new FormatException($"{source}: the file must be a mapping with 'package' and 'policies'.");
        }

        YamlNodes.CheckKeys(root, Keys, source, string.Empty);
        var package = YamlNodes.Scalar(root, "package", source) ?? throw new FormatException($"{source}: 'package' is required, e.g. nuget/Sundew*.");
        var policies = new List<TrustPolicyBody>();
        if (root.Children.TryGetValue(new YamlScalarNode("policies"), out var node) && node is not YamlScalarNode { Value: null or "" })
        {
            if (node is not YamlSequenceNode sequence)
            {
                throw new FormatException($"{source}: 'policies' must be a list.");
            }

            foreach (var item in sequence)
            {
                policies.Add(ReadPolicy(item, source, policies.Count));
            }
        }

        return new TrustFile(YamlNodes.Scalar(root, "account", source), package, policies);
    }

    private static TrustPolicyBody ReadPolicy(YamlNode node, string source, int index)
    {
        if (node is not YamlMappingNode policy)
        {
            throw new FormatException($"{source}: policy {index + 1} must be a mapping with name, issuer, match and allow.");
        }

        var name = YamlNodes.Scalar(policy, "name", source) ?? throw new FormatException($"{source}: policy {index + 1} needs a 'name'.");
        var prefix = $"policies.{name}.";
        YamlNodes.CheckKeys(policy, PolicyKeys, source, prefix);
        var issuer = YamlNodes.Scalar(policy, "issuer", source) ?? throw new FormatException($"{source}: policy '{name}' needs an 'issuer', e.g. github.");
        if (!policy.Children.TryGetValue(new YamlScalarNode("match"), out var matchNode) || matchNode is not YamlMappingNode match)
        {
            throw new FormatException($"{source}: policy '{name}' needs 'match' with at least a repository.");
        }

        YamlNodes.CheckKeys(match, MatchKeys, source, prefix + "match.");
        var allow = YamlNodes.Strings(policy, "allow", source);
        if (allow.Count == 0)
        {
            throw new FormatException($"{source}: policy '{name}' needs 'allow': stable, prerelease and/or bump.");
        }

        return new TrustPolicyBody(
            name,
            issuer,
            new TrustMatchBody(
                YamlNodes.Scalar(match, "repository", source) ?? throw new FormatException($"{source}: policy '{name}' needs 'match.repository'."),
                YamlNodes.Scalar(match, "repositoryId", source),
                YamlNodes.Scalar(match, "ownerId", source),
                Optional(match, "workflow", source),
                Optional(match, "ref", source),
                Optional(match, "environment", source)),
            allow);
    }

    private static List<string>? Optional(YamlMappingNode node, string key, string source) =>
        node.Children.ContainsKey(new YamlScalarNode(key)) ? YamlNodes.Strings(node, key, source) : null;
}

/// <summary>A trust policy file.</summary>
/// <param name="Account">The account, or <c>null</c> to take it from <c>--account</c>.</param>
/// <param name="Package">The package or prefix the policies cover.</param>
/// <param name="Policies">The policies.</param>
internal sealed record TrustFile(string? Account, string Package, IReadOnlyList<TrustPolicyBody> Policies);
