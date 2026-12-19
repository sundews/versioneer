// --------------------------------------------------------------------------------------------------------------------
// <copyright file="SchemeKind.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

/// <summary>The kinds of <see cref="VersioningScheme"/>.</summary>
public enum SchemeKind
{
    /// <summary><c>Major.Minor.Patch</c>; the line is <c>Major.Minor</c>.</summary>
    ThreePart,

    /// <summary><c>Major.Minor.Patch.Revision</c>; the line is <c>Major.Minor.Patch</c>.</summary>
    FourPart,

    /// <summary>Date parts followed by a counter; the line is the period.</summary>
    Calendar,
}
