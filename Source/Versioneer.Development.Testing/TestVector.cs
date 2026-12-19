// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TestVector.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.Testing;

using System;
using System.Collections.Generic;
using NuGet.Versioning;
using Versioneer.Domain.Versioning;

/// <summary>A case from <c>Spec/test-vectors.json</c>.</summary>
public sealed record TestVector(
    string Id,
    VersionInput Input,
    IReadOnlyList<NuGetVersion> KnownVersions,
    DateTime BuildDateTime,
    string? ExpectedVersion,
    string? ExpectedFullVersion,
    bool ExpectedValidNuGetVersion,
    string? ExpectedError)
{
    public override string ToString() => this.Id;
}
