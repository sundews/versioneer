// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Bump.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

/// <summary>Requests a new line (implementation plan §3.3). A one-off request taken from the current run.</summary>
public enum Bump
{
    /// <summary>Stay in the release base's line.</summary>
    None,

    /// <summary>Move to the next patch line. Only valid for revision modes.</summary>
    Patch,

    /// <summary>Move to the next minor line.</summary>
    Minor,

    /// <summary>Move to the next major line.</summary>
    Major,
}
