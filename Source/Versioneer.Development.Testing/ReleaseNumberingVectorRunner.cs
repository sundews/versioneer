// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseNumberingVectorRunner.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.Testing;

using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using NuGet.Versioning;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Versioning;

/// <summary>
/// Runs the cases of <c>Spec/bump-vectors.json</c> through <see cref="ReleaseNumbering"/>. Taken is the state's known
/// versions plus the version of each stable request before; only the release base is on the build's history. The version
/// and the error code are compared; the line and the message aren't.
/// </summary>
public static class ReleaseNumberingVectorRunner
{
    /// <summary>The stage of the prerelease requests, as in their labels.</summary>
    public const string PrereleaseStage = "dev";

    /// <summary>Runs a case through <see cref="ReleaseNumbering.Next"/>.</summary>
    /// <param name="vector">The case.</param>
    /// <param name="packageName">The package's name, named in messages.</param>
    public static void Run(BumpVector vector, string packageName)
    {
        ArgumentNullException.ThrowIfNull(vector);
        EcosystemRegistry.Default.TryGet("nuget", out var ecosystem).Should().BeTrue();
        var scheme = vector.State.Scheme;
        var taken = new List<NuGetVersion>(vector.State.Known);
        for (var index = 0; index < vector.Requests.Count; index++)
        {
            var request = vector.Requests[index];
            var key = $"{vector.Id}#{index + 1}";
            var releaseBase = request.ReleaseBase is { } value ? NuGetVersion.Parse(value) : null;
            var takenVersions = taken.Select(x => new TakenVersion(x, releaseBase != null && VersionComparer.Version.Equals(x, releaseBase))).ToList();
            if (releaseBase != null && !taken.Contains(releaseBase, VersionComparer.Version))
            {
                // The release base is a release tag or a pending marker, so it is taken too.
                takenVersions.Add(new TakenVersion(releaseBase, true));
            }

            var input = new ReleaseNumberingInput(
                packageName,
                scheme,
                PatchSteps.For(scheme, vector.State.PatchStep),
                takenVersions,
                releaseBase,
                request.Hotfix,
                request.Bump,
                request.Base is { } configuredBase ? NuGetVersion.Parse(configuredBase) : null,
                request.IsStable,
                request.IsStable ? "production" : PrereleaseStage,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                request.At ?? vector.BuildDateTime,
                ecosystem!);
            if (request.ExpectedError is { } expectedError)
            {
                var act = () => ReleaseNumbering.Next(input);
                act.Should().Throw<VersioningException>(key).Which.Error.Should().Be(expectedError, key);
                continue;
            }

            var result = ReleaseNumbering.Next(input);
            result.Version.ToNormalizedString().Should().Be(request.ExpectedVersion, key);
            if (request.IsStable)
            {
                taken.Add(result.Version);
            }
        }
    }
}
