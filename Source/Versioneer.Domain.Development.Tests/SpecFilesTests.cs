// --------------------------------------------------------------------------------------------------------------------
// <copyright file="SpecFilesTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Development.Tests;

using System;
using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Development.Testing;
using Versioneer.Domain.Versioning;

/// <summary>Checks that the shared test-case files are well-formed and only use known modes and bumps.</summary>
public class SpecFilesTests
{
    [Test]
    [Arguments("test-vectors.json")]
    [Arguments("bump-vectors.json")]
    public void Spec_file_has_unique_case_ids(string fileName)
    {
        using var document = Load(fileName);

        var ids = document.RootElement.GetProperty("cases").EnumerateArray().Select(x => x.GetProperty("id").GetString()).ToList();

        ids.Should().NotBeEmpty();
        ids.Should().OnlyHaveUniqueItems();
    }

    [Test]
    public void Test_vectors_use_known_modes_and_have_a_result()
    {
        using var document = Load("test-vectors.json");

        foreach (var testCase in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            var id = testCase.GetProperty("id").GetString();
            var mode = testCase.GetProperty("input").GetProperty("mode").GetString();
            Enum.TryParse<VersioningMode>(mode, out _).Should().BeTrue($"case {id} uses mode {mode}");
            var expected = testCase.GetProperty("expected");
            (expected.TryGetProperty("version", out _) || expected.TryGetProperty("error", out _)).Should().BeTrue($"case {id} needs a version or an error");
        }
    }

    [Test]
    public void Bump_vectors_use_known_schemes_and_bumps()
    {
        using var document = Load("bump-vectors.json");

        foreach (var testCase in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            var id = testCase.GetProperty("id").GetString();
            var scheme = testCase.GetProperty("state").GetProperty("scheme");
            if (scheme.ValueKind != JsonValueKind.Null)
            {
                VersioningScheme.TryParse(scheme.GetString(), out _, out var error).Should().BeTrue($"case {id}: {error}");
            }

            foreach (var request in testCase.GetProperty("requests").EnumerateArray())
            {
                var bump = request.GetProperty("bump").GetString();
                Enum.TryParse<Bump>(bump, ignoreCase: true, out _).Should().BeTrue($"case {id} uses bump {bump}");
            }
        }
    }

    private static JsonDocument Load(string fileName) => SpecFiles.Load(fileName);
}
