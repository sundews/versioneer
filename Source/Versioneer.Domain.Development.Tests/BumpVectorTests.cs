// --------------------------------------------------------------------------------------------------------------------
// <copyright file="BumpVectorTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Development.Tests;

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TUnit.Core;
using Versioneer.Development.Testing;

/// <summary>Runs <c>Spec/bump-vectors.json</c> through <see cref="Allocation.NextVersionService"/> with an in-memory store.</summary>
public class BumpVectorTests
{
    public static IEnumerable<string> CaseIds() => SpecFiles.LoadBumpVectors().Select(x => x.Id);

    [Test]
    [MethodDataSource(nameof(CaseIds))]
    public async Task Line_and_bump_rules_match_the_spec(string id)
    {
        var vector = SpecFiles.LoadBumpVectors().Single(x => x.Id == id);
        using var harness = new InMemoryBumpVectorHarness();
        await BumpVectorRunner.RunAsync(vector, harness, "Spec.Package");
    }
}
