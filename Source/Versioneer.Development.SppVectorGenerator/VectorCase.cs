// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VectorCase.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------
namespace Versioneer.Development.SppVectorGenerator;

using System.Collections.Generic;
using Sundew.Packaging.Versioning;

/// <summary>One input to SPP's versioner.</summary>
internal sealed record VectorCase(
    string Id,
    VersioningMode Mode,
    string BaseVersion,
    bool IsStable,
    string Stage,
    IReadOnlyList<string> KnownVersions,
    string? PrereleaseFormat = null,
    string? Prefix = null,
    string? Postfix = null,
    string? Metadata = null,
    string? MetadataFormat = null,
    string? Parameter = null,
    string? ForceVersion = null,
    string? VersionFormat = null);
