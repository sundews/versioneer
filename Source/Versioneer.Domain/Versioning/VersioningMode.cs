// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersioningMode.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

/// <summary>Determines how numbers are counted inside a line. Mirrors SPP's <c>VersioningMode</c>.</summary>
public enum VersioningMode
{
    /// <summary>The patch is the latest stable patch in the <c>Major.Minor</c> line, plus 1.</summary>
    AutomaticLatestPatch,

    /// <summary>The revision is the latest stable revision in the <c>Major.Minor.Patch</c> line, plus 1.</summary>
    AutomaticLatestRevision,

    /// <summary>Stable builds use the base as-is. Prereleases increment the patch if the stable base version exists.</summary>
    IncrementPatchIfStableExistForPrerelease,

    /// <summary>The patch of the base is incremented by 1. Nothing is taken from the counter.</summary>
    AlwaysIncrementPatch,

    /// <summary>The base is used as-is. Nothing is taken from the counter.</summary>
    NoChange,
}
