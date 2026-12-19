// --------------------------------------------------------------------------------------------------------------------
// <copyright file="BumpVectorRunner.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.Testing;

using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using NuGet.Versioning;
using Versioneer.Domain.Allocation;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Leases;
using Versioneer.Domain.Versioning;

/// <summary>Runs a case from <c>Spec/bump-vectors.json</c> through <see cref="NextVersionService"/>.</summary>
public static partial class BumpVectorRunner
{
    /// <summary>The stage used for prereleases, as stated in the file's description.</summary>
    public const string PrereleaseStage = "dev";

    /// <summary>
    /// The version the harnesses record as seen on the expected feed of a case with <c>hasExpectedFeed</c>, before its
    /// requests: in a line no case uses, so it changes none of their lines or counters. A repeated bump follows the
    /// feeds only once they have seen a version of the package (plan §3.3); the cases describe such packages.
    /// </summary>
    public static readonly NuGetVersion SeenBeforeVersion = new(0, 0, 1);

    /// <summary>The workload that takes the leases of requests with a lease base.</summary>
    private static readonly LeaseHolder Holder = new("oidc:test:bump-vectors", "bump-vectors", null);

    public static async Task RunAsync(BumpVector vector, IBumpVectorHarness harness, string packageName)
    {
        ArgumentNullException.ThrowIfNull(vector);
        ArgumentNullException.ThrowIfNull(harness);
        var key = new PackageKey("nuget", packageName, packageName.ToLowerInvariant());
        var store = await harness.CreateStoreAsync(key, vector.State, vector.BuildDateTime);
        var service = new NextVersionService(store, EcosystemRegistry.Default);
        var leases = new LeaseService(store, EcosystemRegistry.Default);
        var currentLine = vector.State.Line;
        for (var index = 0; index < vector.Requests.Count; index++)
        {
            var request = vector.Requests[index];
            var because = $"{vector.Id}, request {index + 1}";
            if (harness.HasClock)
            {
                harness.SetUtcNow(request.At ?? vector.BuildDateTime);
            }

            if (request.SeenInLineBefore == true && currentLine.HasValue)
            {
                await harness.MarkSeenAsync(key, currentLine.Value);
            }

            // A request with a lease base takes the package's lease and stores the base on it first (ADR 0022), as a
            // hotfix when it says so (ADR 0023); setting the base is part of the request, so its refusal is the result.
            Guid? leaseId = null;
            if (request.HasLeaseBase)
            {
                var lease = await leases.TakeAsync(new TakeLeaseRequest(key.Ecosystem, key.Name, Holder, "production", null, null, null, null), CancellationToken.None);
                leaseId = lease.Lease.Id;
            }

            var next = new NextVersionRequest(
                key.Ecosystem,
                key.Name,
                request.HasScheme ? request.Scheme : vector.State.Scheme?.Name,
                request.Base,
                request.Bump,
                request.IsStable ? "production" : PrereleaseStage,
                request.IsStable,
                Actor: Holder.Subject,
                LeaseId: leaseId,
                HotfixBase: request.HotfixBase);
            async Task<NextVersionResult> NextAsync()
            {
                if (leaseId is { } id)
                {
                    await leases.SetBaseAsync(key.Ecosystem, key.Name, id, Holder, request.LeaseBase, null, request.Hotfix, CancellationToken.None);
                }

                return await service.NextAsync(next, CancellationToken.None);
            }

            if (request.ExpectedError is { } expectedError)
            {
                var act = NextAsync;
                (await act.Should().ThrowAsync<VersioningException>(because)).Which.Error.Should().Be(expectedError, because);
                if (leaseId is { } failed)
                {
                    await leases.ReleaseAsync(key.Ecosystem, key.Name, failed, Holder, CancellationToken.None);
                }

                continue;
            }

            var result = await NextAsync();
            var expectedVersion = request.ExpectedVersion!;
            var actualVersion = result.Version;
            if (!harness.HasClock)
            {
                expectedVersion = Timestamp().Replace(expectedVersion, "u<timestamp>");
                actualVersion = Timestamp().Replace(actualVersion, "u<timestamp>");
            }

            actualVersion.Should().Be(expectedVersion, because);
            result.CurrentLine.Should().Be(request.ExpectedLine?.ToString(), because);
            result.LineMoved.Should().Be(request.ExpectedLineMoved, because);
            currentLine = request.ExpectedLine ?? currentLine;
        }
    }

    [GeneratedRegex(@"u\d{8}-\d{6}")]
    private static partial Regex Timestamp();
}
