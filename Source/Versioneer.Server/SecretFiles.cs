// --------------------------------------------------------------------------------------------------------------------
// <copyright file="SecretFiles.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.Memory;

/// <summary>
/// Reads configuration from secret files, as Docker and Kubernetes mount them (plan §12): one file per key, named like
/// an environment variable (<c>ConnectionStrings__Versioneer</c>, <c>Versioneer__Auth__SigningKey</c>). They override
/// environment variables and appsettings; the command line still overrides them.
/// </summary>
public static class SecretFiles
{
    /// <summary>The environment variable naming the folder; the default is <see cref="DefaultDirectory"/>.</summary>
    public const string DirectoryVariable = "VERSIONEER_SECRETS_DIRECTORY";

    /// <summary>Where Docker mounts secrets.</summary>
    public const string DefaultDirectory = "/run/secrets";

    /// <summary>The folder below the application on a web host, where IIS serves nothing from.</summary>
    public static readonly string WebHostDirectory = Path.Combine("App_Data", "secrets");

    private const int MaxSize = 64 * 1024;

    /// <summary>
    /// Finds the folder: the one named, else <see cref="DefaultDirectory"/>, else <see cref="WebHostDirectory"/>. On Windows
    /// the default isn't looked for: it would be a folder at the drive's root, where other sites of a shared host may write.
    /// </summary>
    /// <param name="configured">The value of <see cref="DirectoryVariable"/>; relative to the application, since IIS runs it in a folder of its own.</param>
    /// <param name="application">The application's folder.</param>
    /// <returns>The folder, which may not exist.</returns>
    public static string FindDirectory(string? configured, string application)
    {
        if (configured != null)
        {
            return configured.Length == 0 ? string.Empty : Path.GetFullPath(configured, application);
        }

        return !OperatingSystem.IsWindows() && Directory.Exists(DefaultDirectory) ? DefaultDirectory : Path.Combine(application, WebHostDirectory);
    }

    /// <summary>Adds the files in a folder to the configuration, if the folder exists.</summary>
    /// <param name="configuration">The configuration.</param>
    /// <param name="directory">The folder.</param>
    /// <returns>The keys read.</returns>
    public static IReadOnlyList<string> Add(IConfigurationBuilder configuration, string directory)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return [];
        }

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            // Kubernetes adds hidden entries (..data) next to the secrets; editors leave backups.
            var name = Path.GetFileName(file);
            if (name.StartsWith('.') || name.EndsWith('~') || new FileInfo(file).Length > MaxSize)
            {
                continue;
            }

            values[name.Replace("__", ConfigurationPath.KeyDelimiter, StringComparison.Ordinal)] = File.ReadAllText(file).TrimEnd('\r', '\n');
        }

        if (values.Count == 0)
        {
            return [];
        }

        var source = new MemoryConfigurationSource { InitialData = values };
        var sources = configuration.Sources;
        var commandLine = sources.Select((x, i) => (x, i)).FirstOrDefault(x => x.x is CommandLineConfigurationSource, (null!, -1)).Item2;
        if (commandLine < 0)
        {
            sources.Add(source);
        }
        else
        {
            sources.Insert(commandLine, source);
        }

        return [.. values.Keys];
    }
}
