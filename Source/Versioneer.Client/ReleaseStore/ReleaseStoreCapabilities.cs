// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseStoreCapabilities.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

/// <summary>What a release store can do.</summary>
/// <param name="AtomicComplete">
/// Whether it completes a release (creates the release tag and deletes the marker) in one atomic write: <c>null</c>
/// until it has tried, <c>false</c> once the host turned it down and it falls back to two ordered writes.
/// </param>
internal sealed record ReleaseStoreCapabilities(bool? AtomicComplete);
