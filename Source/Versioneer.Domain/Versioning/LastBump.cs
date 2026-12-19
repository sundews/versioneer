// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LastBump.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

using System;

/// <summary>The last stable bump that moved a package's line. Used to keep retried bumps from bumping twice (plan §3.3).</summary>
/// <param name="Kind">The kind of bump.</param>
/// <param name="Line">The line the bump moved to.</param>
/// <param name="At">When the bump moved the line (UTC, database clock).</param>
public sealed record LastBump(Bump Kind, Line Line, DateTime At);
