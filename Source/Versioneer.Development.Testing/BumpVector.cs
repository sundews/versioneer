// --------------------------------------------------------------------------------------------------------------------
// <copyright file="BumpVector.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.Testing;

using System;
using System.Collections.Generic;
using NuGet.Versioning;
using Versioneer.Domain.Versioning;

/// <summary>A case from <c>Spec/bump-vectors.json</c>.</summary>
public sealed record BumpVector(string Id, BumpVectorState State, IReadOnlyList<BumpVectorRequest> Requests, DateTime BuildDateTime)
{
    public override string ToString() => this.Id;
}

/// <summary>
/// The state a bump vector starts from: the scheme, the versions taken (release tags and pending markers) and the patch
/// step (ADR 0023).
/// </summary>
public sealed record BumpVectorState(VersioningScheme Scheme, IReadOnlyList<NuGetVersion> Known, int PatchStep);

/// <summary>One request of a bump vector and its expected result.</summary>
public sealed record BumpVectorRequest(
    string? ReleaseBase, // the highest version taken on the build's history (ADR 0022), or null
    bool Hotfix, // whether the build is a hotfix of the release base (ADR 0023)
    string? Base, // the configured base version
    Bump Bump,
    bool IsStable,
    DateTime? At,
    string? ExpectedVersion,
    VersioningError? ExpectedError);
