// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PostgresBumpVectorTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Development.Tests;

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TUnit.Core;
using Versioneer.Development.Testing;

/// <summary>
/// Runs <c>Spec/bump-vectors.json</c> against PostgreSQL. Cases that set the clock only run in memory
/// (Versioneer.Domain.Development.Tests), since the database clock can't be set.
/// </summary>
[ClassDataSource<MigratedDatabaseFixture>(Shared = SharedType.PerClass)]
public sealed class PostgresBumpVectorTests
{
    private readonly MigratedDatabaseFixture fixture;

    public PostgresBumpVectorTests(MigratedDatabaseFixture fixture)
    {
        this.fixture = fixture;
    }

    public static IEnumerable<string> CaseIds() => SpecFiles.LoadBumpVectors().Where(x => !x.UsesClock).Select(x => x.Id);

    [Test]
    [RequiresPostgres]
    [MethodDataSource(nameof(CaseIds))]
    public Task Line_and_bump_rules_match_the_spec(string id)
    {
        var vector = SpecFiles.LoadBumpVectors().Single(x => x.Id == id);
        var packageName = "Spec." + id.Replace('/', '.').Replace("-", string.Empty, System.StringComparison.Ordinal);
        return BumpVectorRunner.RunAsync(vector, new PostgresBumpVectorHarness(this.fixture.DataSource), packageName);
    }
}
