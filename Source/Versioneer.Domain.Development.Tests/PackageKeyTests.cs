// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PackageKeyTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Development.Tests;

using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Versioning;

/// <summary>Resolving a package from the ecosystem and name a client sent (<see cref="PackageKey.Resolve"/>).</summary>
public class PackageKeyTests
{
    [Test]
    [Arguments("nuget", "Case.Package", "nuget", "case.package")]
    [Arguments("NuGet", "case.PACKAGE", "nuget", "case.package")]
    [Arguments("semver", "my-tool", "semver", "my-tool")]
    public void Names_are_normalized_per_ecosystem_and_keep_what_was_sent(string ecosystem, string name, string expectedEcosystem, string normalized)
    {
        var key = PackageKey.Resolve(EcosystemRegistry.Default, ecosystem, name);

        key.Should().Be(new PackageKey(expectedEcosystem, name, normalized));
        key.ToString().Should().Be($"{expectedEcosystem}/{name}");
    }

    [Test]
    [Arguments("cobol", "Some.Package", VersioningError.UnknownEcosystem, "Unknown ecosystem 'cobol'.")]
    [Arguments("nuget", "not a name", VersioningError.InvalidPackageName, "'not a name' isn't a valid nuget package name.")]
    [Arguments("nuget", "", VersioningError.InvalidPackageName, "'' isn't a valid nuget package name.")]
    public void Unknown_ecosystems_and_invalid_names_are_refused(string ecosystem, string name, VersioningError error, string message)
    {
        var act = () => PackageKey.Resolve(EcosystemRegistry.Default, ecosystem, name);

        act.Should().Throw<VersioningException>().WithMessage(message).Which.Error.Should().Be(error);
    }
}
