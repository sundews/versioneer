// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Program.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.SppVectorGenerator;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using NuGet.Versioning;
using Sundew.Packaging.Staging;
using Sundew.Packaging.Versioning;

/// <summary>
/// Runs SPP's <see cref="PackageVersioner"/> over a matrix of inputs and writes the results as test vectors.
/// The "known versions" of a case play the role of the feed in SPP, and of the release tags and pending markers in Versioneer.
/// </summary>
public static class Program
{
    private const string PackageId = "Sample.Package";
    private static readonly DateTime BuildDateTime = new(2026, 11, 26, 10, 20, 30, DateTimeKind.Utc);

    /// <summary>Generates the vectors.</summary>
    /// <param name="args">The output path, and optionally the source commit of Sundew.Packaging.</param>
    /// <returns>The exit code.</returns>
    public static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        var outputPath = args.Length > 0 ? args[0] : "test-vectors.json";
        var sourceCommit = args.Length > 1 ? args[1] : "unknown";

        var cases = Cases.All().ToList();
        var duplicateIds = cases.GroupBy(x => x.Id).Where(x => x.Count() > 1).Select(x => x.Key).ToList();
        if (duplicateIds.Count > 0)
        {
            Console.Error.WriteLine($"Duplicate case ids: {string.Join(", ", duplicateIds)}");
            return 1;
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("formatVersion", 1);
            writer.WriteString("description", "Generated from Sundew.Packaging's PackageVersioner by Versioneer.Development.SppVectorGenerator. Do not edit by hand. knownVersions are the versions SPP would find on the feed; in Versioneer they are the release tags and pending markers of the package.");
            writer.WriteString("source", $"sundews/Sundew.Packaging@{sourceCommit}");
            writer.WriteString("buildDateTime", BuildDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
            writer.WriteStartArray("cases");
            foreach (var vectorCase in cases)
            {
                WriteCase(writer, vectorCase);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        var json = Encoding.UTF8.GetString(stream.ToArray()).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
        File.WriteAllText(outputPath, json, new UTF8Encoding(false));
        Console.WriteLine($"Wrote {cases.Count} cases to {Path.GetFullPath(outputPath)}");
        return 0;
    }

    private static void WriteCase(Utf8JsonWriter writer, VectorCase vectorCase)
    {
        writer.WriteStartObject();
        writer.WriteString("id", vectorCase.Id);
        writer.WriteStartObject("input");
        writer.WriteString("mode", vectorCase.Mode.ToString());
        writer.WriteString("baseVersion", vectorCase.BaseVersion);
        writer.WriteBoolean("isStable", vectorCase.IsStable);
        writer.WriteString("stage", vectorCase.Stage);
        WriteOptional(writer, "prereleaseFormat", vectorCase.PrereleaseFormat);
        WriteOptional(writer, "prefix", vectorCase.Prefix);
        WriteOptional(writer, "postfix", vectorCase.Postfix);
        WriteOptional(writer, "metadata", vectorCase.Metadata);
        WriteOptional(writer, "metadataFormat", vectorCase.MetadataFormat);
        WriteOptional(writer, "parameter", vectorCase.Parameter);
        WriteOptional(writer, "forceVersion", vectorCase.ForceVersion);
        WriteOptional(writer, "versionFormat", vectorCase.VersionFormat);
        writer.WriteStartArray("knownVersions");
        foreach (var knownVersion in vectorCase.KnownVersions)
        {
            writer.WriteStringValue(knownVersion);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();

        writer.WriteStartObject("expected");
        try
        {
            var version = Run(vectorCase);
            var fullVersion = version.ToFullString();
            writer.WriteString("version", version.ToNormalizedString());
            writer.WriteString("fullVersion", fullVersion);
            writer.WriteBoolean("isValidNuGetVersion", NuGetVersion.TryParse(fullVersion, out _));
        }
        catch (Exception exception)
        {
            var inner = exception is AggregateException { InnerException: { } innerException } ? innerException : exception;
            writer.WriteString("error", inner.GetType().Name);
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value != null)
        {
            writer.WriteString(name, value);
        }
    }

    private static NuGetVersion Run(VectorCase vectorCase)
    {
        var known = vectorCase.KnownVersions.Select(NuGetVersion.Parse).ToList();
        var versioner = new PackageVersioner(new FakePackageExistsCommand(known), new FakeLatestPackageVersionCommand(known), new NullLogger());
        var stage = new Stage(
            null,
            "push-source",
            null,
            null,
            null,
            vectorCase.Stage,
            vectorCase.Stage,
            vectorCase.IsStable,
            "feed-source",
            vectorCase.PrereleaseFormat,
            null,
            null,
            true,
            BuildPromotion.None);
        return versioner.GetVersion(
            PackageId,
            NuGetVersion.Parse(vectorCase.BaseVersion),
            vectorCase.VersionFormat,
            vectorCase.ForceVersion,
            vectorCase.Mode,
            new SelectedStage(stage, vectorCase.Prefix, vectorCase.Postfix),
            [new NuGet.Configuration.PackageSource("feed-source")],
            BuildDateTime,
            vectorCase.Metadata,
            vectorCase.MetadataFormat,
            vectorCase.Parameter ?? string.Empty);
    }
}
