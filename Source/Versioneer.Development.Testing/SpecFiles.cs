// --------------------------------------------------------------------------------------------------------------------
// <copyright file="SpecFiles.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.Testing;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using NuGet.Versioning;
using Versioneer.Domain.Versioning;

/// <summary>Reads <c>Spec/test-vectors.json</c> and <c>Spec/bump-vectors.json</c>.</summary>
public static class SpecFiles
{
    public static JsonDocument Load(string fileName) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Spec", fileName)));

    public static IReadOnlyList<TestVector> LoadTestVectors()
    {
        using var document = Load("test-vectors.json");
        var buildDateTime = ParseUtc(document.RootElement.GetProperty("buildDateTime").GetString()!);
        return document.RootElement.GetProperty("cases").EnumerateArray().Select(x => ReadTestVector(x, buildDateTime)).ToList();
    }

    public static IReadOnlyList<BumpVector> LoadBumpVectors()
    {
        using var document = Load("bump-vectors.json");
        var buildDateTime = ParseUtc(document.RootElement.GetProperty("buildDateTime").GetString()!);
        return document.RootElement.GetProperty("cases").EnumerateArray().Select(x => ReadBumpVector(x, buildDateTime)).ToList();
    }

    private static TestVector ReadTestVector(JsonElement element, DateTime buildDateTime)
    {
        var input = element.GetProperty("input");
        var expected = element.GetProperty("expected");
        var versionInput = new VersionInput(
            Enum.Parse<VersioningMode>(input.GetProperty("mode").GetString()!),
            NuGetVersion.Parse(input.GetProperty("baseVersion").GetString()!),
            input.GetProperty("isStable").GetBoolean(),
            input.GetProperty("stage").GetString()!,
            OptionalString(input, "prereleaseFormat"),
            OptionalString(input, "prefix"),
            OptionalString(input, "postfix"),
            OptionalString(input, "metadata"),
            OptionalString(input, "metadataFormat"),
            OptionalString(input, "parameter"),
            OptionalString(input, "forceVersion"),
            OptionalString(input, "versionFormat"));
        var known = input.GetProperty("knownVersions").EnumerateArray().Select(x => NuGetVersion.Parse(x.GetString()!)).ToList();
        return new TestVector(
            element.GetProperty("id").GetString()!,
            versionInput,
            known,
            buildDateTime,
            OptionalString(expected, "version"),
            OptionalString(expected, "fullVersion"),
            !expected.TryGetProperty("isValidNuGetVersion", out var valid) || valid.GetBoolean(),
            OptionalString(expected, "error"));
    }

    private static BumpVector ReadBumpVector(JsonElement element, DateTime buildDateTime)
    {
        var state = element.GetProperty("state");
        var line = OptionalString(state, "line");
        var bumpState = new BumpVectorState(
            OptionalString(state, "scheme") is { } scheme ? VersioningScheme.Parse(scheme) : null,
            line == null ? null : ParseLine(line),
            state.GetProperty("known").EnumerateArray().Select(x => NuGetVersion.Parse(x.GetString()!)).ToList(),
            state.GetProperty("hasExpectedFeed").GetBoolean(),
            state.GetProperty("seenInLine").GetBoolean(),
            state.TryGetProperty("patchStep", out var step) ? step.GetInt32() : PatchSteps.Default);
        var requests = element.GetProperty("requests").EnumerateArray().Select(ReadBumpRequest).ToList();
        return new BumpVector(element.GetProperty("id").GetString()!, bumpState, requests, buildDateTime);
    }

    private static BumpVectorRequest ReadBumpRequest(JsonElement element)
    {
        var expected = element.GetProperty("expected");
        var at = OptionalString(element, "at");
        bool? seenBefore = element.TryGetProperty("seenInLineBefore", out var seen) ? seen.GetBoolean() : null;
        var expectedLine = OptionalString(expected, "line");
        return new BumpVectorRequest(
            element.TryGetProperty("scheme", out _),
            OptionalString(element, "scheme"),
            OptionalString(element, "base"),
            Enum.Parse<Bump>(element.GetProperty("bump").GetString()!, ignoreCase: true),
            element.GetProperty("isStable").GetBoolean(),
            at == null ? null : ParseUtc(at),
            seenBefore,
            OptionalString(expected, "version"),
            expectedLine == null ? null : ParseLine(expectedLine),
            expected.TryGetProperty("lineMoved", out var moved) && moved.GetBoolean(),
            OptionalString(expected, "error") is { } error ? Enum.Parse<VersioningError>(error) : null,
            element.TryGetProperty("leaseBase", out _),
            OptionalString(element, "leaseBase"),
            element.TryGetProperty("hotfix", out var hotfix) && hotfix.GetBoolean(),
            OptionalString(element, "hotfixBase"));
    }

    private static Line ParseLine(string value) =>
        Line.TryParse(value, out var line) ? line : throw new FormatException($"Invalid line {value}");

    private static string? OptionalString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTime ParseUtc(string value) =>
        DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
}
