// --------------------------------------------------------------------------------------------------------------------
// <copyright file="NextVersionResult.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Allocation;

/// <summary>The answer to a <see cref="NextVersionRequest"/> or <see cref="RecordVersionRequest"/>.</summary>
/// <param name="Version">The normalized version, without metadata.</param>
/// <param name="FullVersion">The version with metadata.</param>
/// <param name="Scheme">The package's scheme, e.g. <c>three-part</c>.</param>
/// <param name="Line">The line the version is in.</param>
/// <param name="CurrentLine">The package's current line after the request. Differs from <paramref name="Line"/> for maintenance builds and previews.</param>
/// <param name="Allocated">Whether the version was handed out from the line's counter (or recorded).</param>
/// <param name="Reused">Whether an earlier attempt of the same CI run already got this version.</param>
/// <param name="LineMoved">Whether the request moved the package's current line.</param>
/// <param name="Commit">The commit stored with the allocation (ADR 0021), or <c>null</c>.</param>
/// <param name="Hotfix">Whether the version is a hotfix of the lease's release base (ADR 0023): the next patch in its room.</param>
public sealed record NextVersionResult(
    string Version,
    string FullVersion,
    string Scheme,
    string Line,
    string? CurrentLine,
    bool Allocated,
    bool Reused,
    bool LineMoved,
    string? Commit = null,
    bool Hotfix = false);
