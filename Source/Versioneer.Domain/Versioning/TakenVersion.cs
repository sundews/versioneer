// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TakenVersion.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

using NuGet.Versioning;

/// <summary>A stable version a package has taken: a release tag or a pending marker, on the build's history or not.</summary>
/// <param name="Version">The version.</param>
/// <param name="InHeadHistory">Whether its commit is on the build's history.</param>
public sealed record TakenVersion(NuGetVersion Version, bool InHeadHistory);
