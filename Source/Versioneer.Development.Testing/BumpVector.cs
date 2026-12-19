// --------------------------------------------------------------------------------------------------------------------
// <copyright file="BumpVector.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.Testing;

using System;
using System.Collections.Generic;
using System.Linq;
using NuGet.Versioning;
using Versioneer.Domain.Versioning;

/// <summary>A case from <c>Spec/bump-vectors.json</c>.</summary>
public sealed record BumpVector(string Id, BumpVectorState State, IReadOnlyList<BumpVectorRequest> Requests, DateTime BuildDateTime)
{
    /// <summary>
    /// Gets a value indicating whether the case needs a store with a controllable clock: a request sets the time, or
    /// the scheme is a calendar scheme, whose line comes from the clock.
    /// </summary>
    public bool UsesClock => this.Requests.Any(x => x.At.HasValue) || this.State.Scheme?.Kind == SchemeKind.Calendar;

    public override string ToString() => this.Id;
}

/// <summary>The package state a bump vector starts from; <paramref name="PatchStep"/> is the package's patch step (ADR 0023).</summary>
public sealed record BumpVectorState(VersioningScheme? Scheme, Line? Line, IReadOnlyList<NuGetVersion> Known, bool HasExpectedFeed, bool SeenInLine, int PatchStep = PatchSteps.Default);

/// <summary>One request of a bump vector and its expected result.</summary>
public sealed record BumpVectorRequest(
    bool HasScheme, // whether the request has its own scheme; otherwise it sends the state's
    string? Scheme,
    string? Base,
    Bump Bump,
    bool IsStable,
    DateTime? At,
    bool? SeenInLineBefore,
    string? ExpectedVersion,
    Line? ExpectedLine,
    bool ExpectedLineMoved,
    VersioningError? ExpectedError,
    bool HasLeaseBase = false, // whether the request is made with a lease whose release base is set (ADR 0022)
    string? LeaseBase = null,
    bool Hotfix = false, // whether the lease's base is set as a hotfix (ADR 0023)
    string? HotfixBase = null); // a prerelease's hotfix base, without a lease (ADR 0023)
