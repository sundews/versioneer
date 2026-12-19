// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TestVectorTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Development.Tests;

using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using NuGet.Versioning;
using TUnit.Core;
using Versioneer.Development.Testing;
using Versioneer.Domain.Versioning;

/// <summary>Runs <c>Spec/test-vectors.json</c>, generated from SPP's own code, against <see cref="VersionCalculator"/>.</summary>
public class TestVectorTests
{
    public static IEnumerable<string> CaseIds() => SpecFiles.LoadTestVectors().Select(x => x.Id);

    [Test]
    [MethodDataSource(nameof(CaseIds))]
    public void Calculator_matches_SPP(string id)
    {
        var vector = SpecFiles.LoadTestVectors().Single(x => x.Id == id);

        var version = VersionCalculator.Calculate(vector.Input, vector.KnownVersions, vector.BuildDateTime);

        version.ToNormalizedString().Should().Be(vector.ExpectedVersion);
        version.ToFullString().Should().Be(vector.ExpectedFullVersion);
        NuGetVersion.TryParse(version.ToFullString(), out _).Should().Be(vector.ExpectedValidNuGetVersion);
    }
}
