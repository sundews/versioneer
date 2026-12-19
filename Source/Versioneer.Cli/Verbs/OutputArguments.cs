// --------------------------------------------------------------------------------------------------------------------
// <copyright file="OutputArguments.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Cli.Verbs;

using System;
using System.Collections.Generic;
using Sundew.CommandLine;
using Versioneer.Client.Output;

/// <summary>The spt-compatible output options.</summary>
internal static class OutputArguments
{
    /// <summary>Adds the options.</summary>
    /// <param name="builder">The builder.</param>
    /// <param name="formats">The formats.</param>
    /// <param name="getFile">Gets the output file.</param>
    /// <param name="setFile">Sets the output file.</param>
    /// <param name="names">The names a format can use, or <c>null</c> for a version's.</param>
    /// <param name="defaultValueText">What is printed without formats, or <c>null</c> for the full version.</param>
    public static void Configure(IArgumentsBuilder builder, List<string> formats, Func<string?> getFile, Action<string> setFile, string[]? names = null, string? defaultValueText = null)
    {
        builder.AddOptionalList(
            "o",
            "output-formats",
            formats,
            $@"Formats written to stdout, or appended to a file with >file|format, as in spt.
Names: {string.Join(", ", names ?? OutputFormats.Names)}",
            defaultValueText: defaultValueText ?? "prints the full version");
        builder.AddOptional("of", "output-file", getFile, setFile, "The file for formats that start with >|, e.g. $GITHUB_OUTPUT");
    }
}
