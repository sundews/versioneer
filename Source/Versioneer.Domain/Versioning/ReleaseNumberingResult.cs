// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseNumberingResult.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

using NuGet.Versioning;

/// <summary>The result of <see cref="ReleaseNumbering.Next"/>.</summary>
/// <param name="Version">The version, with its prerelease label and metadata.</param>
/// <param name="Line">The line the version is in.</param>
/// <param name="Hotfix">Whether the version is a hotfix of the release base, or a preview of one (ADR 0023).</param>
/// <param name="Forced">Whether the version is the forced version.</param>
public sealed record ReleaseNumberingResult(NuGetVersion Version, Line Line, bool Hotfix, bool Forced);
