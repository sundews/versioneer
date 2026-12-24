// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseSource.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

/// <summary>Where <see cref="ReleaseCatalogs.LoadAsync"/> reads release tags and pending markers.</summary>
internal enum ReleaseSource
{
    /// <summary>The local refs only, e.g. after <see cref="IReleaseStore.SyncAsync"/> or offline.</summary>
    Local,

    /// <summary>The remote's refs (one <c>git ls-remote</c>), merged with the local ones by version.</summary>
    Remote,
}
