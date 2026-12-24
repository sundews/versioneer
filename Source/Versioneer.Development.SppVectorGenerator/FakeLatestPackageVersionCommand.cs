// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FakeLatestPackageVersionCommand.cs" company="Sundews">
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

/// <summary>Same filter as SPP's <c>LatestPackageVersionCommand</c>, over an in-memory list instead of a feed.</summary>
internal sealed class FakeLatestPackageVersionCommand(IReadOnlyList<NuGetVersion> knownVersions) : ILatestPackageVersionCommand
{
    public Task<NuGetVersion?> GetLatestMajorMinorVersion(string packageId, IReadOnlyList<PackageSource> sources, NuGetVersion nuGetVersion, bool includePatchInMatch, bool allowPrerelease)
    {
        return Task.FromResult(knownVersions
            .OrderByDescending(x => x)
            .FirstOrDefault(x =>
                x.Major == nuGetVersion.Major
                && x.Minor == nuGetVersion.Minor
                && (x.Patch == nuGetVersion.Patch || !includePatchInMatch)
                && (!x.IsPrerelease || (allowPrerelease && x.IsPrerelease))));
    }

    public Task<IReadOnlyList<NuGetVersion>> GetMajorMinorVersions(string packageId, IReadOnlyList<PackageSource> sources, NuGetVersion nuGetVersion, bool allowPrerelease)
    {
        return Task.FromResult<IReadOnlyList<NuGetVersion>>(knownVersions
            .Where(x => x.Major == nuGetVersion.Major && x.Minor == nuGetVersion.Minor && (!x.IsPrerelease || allowPrerelease))
            .OrderByDescending(x => x)
            .ToList());
    }
}
