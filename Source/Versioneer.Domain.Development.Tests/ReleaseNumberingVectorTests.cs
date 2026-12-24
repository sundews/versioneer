// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseNumberingVectorTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Development.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Development.Testing;

/// <summary>
/// Runs every case of <c>Spec/bump-vectors.json</c> through <see cref="Versioning.ReleaseNumbering"/>
/// (<see cref="ReleaseNumberingVectorRunner"/>).
/// </summary>
public class ReleaseNumberingVectorTests
{
    public static IEnumerable<string> CaseIds() => SpecFiles.LoadBumpVectors().Select(x => x.Id);

    [Test]
    [MethodDataSource(nameof(CaseIds))]
    public void Release_numbering_matches_the_spec(string id)
    {
        var vector = SpecFiles.LoadBumpVectors().Single(x => x.Id == id);

        ReleaseNumberingVectorRunner.Run(vector, "nuget/Spec.Package");
    }

    [Test]
    public void Counts_of_the_cases()
    {
        var vectors = SpecFiles.LoadBumpVectors();
        (int Cases, int Requests) Count(string group)
        {
            var cases = vectors.Where(x => x.Id.StartsWith(group, StringComparison.Ordinal)).ToList();
            return (cases.Count, cases.Sum(x => x.Requests.Count));
        }

        Count("release-base/").Should().Be((15, 17));
        Count("patch-step/").Should().Be((18, 33));
        Count("calendar/").Should().Be((8, 8));
        Count(string.Empty).Should().Be((41, 58), "every case is in one of the groups");
    }
}
