// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FakePackageExistsCommand.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------
namespace Versioneer.Development.SppVectorGenerator;

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NuGet.Configuration;
using NuGet.Versioning;
using Sundew.Packaging.Versioning.Commands;
using Sundew.Packaging.Versioning.Logging;

/// <summary>Same check as SPP's <c>PackageExistsCommand</c>: Major.Minor.Patch and release label, ignoring revision and metadata.</summary>
internal sealed class FakePackageExistsCommand(IReadOnlyList<NuGetVersion> knownVersions) : IPackageExistsCommand
{
    public Task<bool> ExistsAsync(string packageId, SemanticVersion semanticVersion, IReadOnlyList<PackageSource> packageSources)
    {
        var target = new NuGetVersion(semanticVersion.Major, semanticVersion.Minor, semanticVersion.Patch, semanticVersion.Release);
        return Task.FromResult(knownVersions.Any(x => VersionComparer.Default.Equals(x, target)));
    }
}
