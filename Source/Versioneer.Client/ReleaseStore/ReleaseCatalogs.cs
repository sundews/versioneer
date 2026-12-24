// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseCatalogs.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>Loads a <see cref="ReleaseCatalog"/> from a <see cref="IReleaseStore"/>.</summary>
internal static class ReleaseCatalogs
{
    /// <summary>Loads the catalog.</summary>
    /// <param name="store">The store.</param>
    /// <param name="head">The commit whose history counts, or <c>null</c> for none.</param>
    /// <param name="source">
    /// <see cref="ReleaseSource.Local"/> for the local refs; <see cref="ReleaseSource.Remote"/> for the remote's refs
    /// merged with the local ones (a local entry, which has trailers, wins within its version and kind).
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The catalog.</returns>
    /// <exception cref="ReleaseStoreException">The store couldn't be read; the caller decides whether to fall back to local refs.</exception>
    public static async Task<ReleaseCatalog> LoadAsync(IReleaseStore store, string? head, ReleaseSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        var local = await store.ListLocalAsync(head, cancellationToken).ConfigureAwait(false);
        if (source == ReleaseSource.Local)
        {
            return new ReleaseCatalog(local);
        }

        var remote = await store.ListRemoteAsync(head, cancellationToken).ConfigureAwait(false);
        return new ReleaseCatalog([.. local, .. remote]);
    }
}
