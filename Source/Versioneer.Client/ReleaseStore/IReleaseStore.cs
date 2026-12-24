// --------------------------------------------------------------------------------------------------------------------
// <copyright file="IReleaseStore.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Versioneer.Client.Runs;

/// <summary>
/// Where a package's versions are kept: release tags for released versions, and pending markers for versions a run
/// has reserved but not yet released. Errors throw <see cref="ReleaseStoreException"/>.
/// </summary>
internal interface IReleaseStore
{
    /// <summary>Gets what the store can do.</summary>
    ReleaseStoreCapabilities Capabilities { get; }

    /// <summary>Brings the local release tags and pending markers in line with the remote's (a fetch that prunes them).</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    /// <exception cref="ReleaseStoreException">The remote couldn't be read.</exception>
    Task SyncAsync(CancellationToken cancellationToken);

    /// <summary>Lists the local release tags and pending markers, with their trailers.</summary>
    /// <param name="head">The commit whose history counts for <see cref="ReleaseRef.InHeadHistory"/>, or <c>null</c> for none.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The entries, possibly several per version.</returns>
    /// <exception cref="ReleaseStoreException">git failed.</exception>
    Task<IReadOnlyList<ReleaseRef>> ListLocalAsync(string? head, CancellationToken cancellationToken);

    /// <summary>Lists the remote's release tags and pending markers in one read, without trailers.</summary>
    /// <param name="head">The commit whose history counts for <see cref="ReleaseRef.InHeadHistory"/>, or <c>null</c> for none.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The entries, possibly several per version.</returns>
    /// <exception cref="ReleaseStoreException">The remote couldn't be read.</exception>
    Task<IReadOnlyList<ReleaseRef>> ListRemoteAsync(string? head, CancellationToken cancellationToken);

    /// <summary>Reads the remote's release tag and pending marker of a version.</summary>
    /// <param name="version">The version.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The state.</returns>
    /// <exception cref="ReleaseStoreException">The remote couldn't be read.</exception>
    Task<RemoteVersionState> CheckRemoteAsync(NuGetVersion version, CancellationToken cancellationToken);

    /// <summary>Reserves a version for a commit with a create-only pending marker, then reads it back from the remote.</summary>
    /// <param name="version">The version, stable.</param>
    /// <param name="commit">The commit that is built.</param>
    /// <param name="trailers">The marker's trailers.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The outcome.</returns>
    /// <exception cref="ReleaseStoreException">git failed.</exception>
    Task<ReserveResult> ReserveAsync(NuGetVersion version, string commit, MarkerTrailers trailers, CancellationToken cancellationToken);

    /// <summary>
    /// Turns a version's pending marker into its release tag, with the marker's trailers; repeating it is harmless. Only
    /// this build's marker is completed: its object must be <paramref name="markerId"/>, or, without one, its
    /// <c>Versioneer-Run</c> trailer must not name another run.
    /// </summary>
    /// <param name="version">The version.</param>
    /// <param name="run">The run, compared with the marker's and an existing tag's <c>Versioneer-Run</c> trailer, or <c>null</c>.</param>
    /// <param name="markerId">The marker's object as <c>vnr conclude</c> reported it, or <c>null</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The outcome.</returns>
    /// <exception cref="ReleaseStoreException">git failed.</exception>
    Task<CompleteResult> CompleteAsync(NuGetVersion version, RunIdentity? run, string? markerId, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes a version's pending marker if it is this run attempt's own: its <c>Versioneer-Run</c> trailer names the
    /// run, and either its object is <paramref name="markerId"/> (and its <c>Versioneer-Run-Attempt</c>, if both name
    /// one, is the run's attempt) or, without one, its <c>Versioneer-Run-Attempt</c> trailer names the run's attempt.
    /// </summary>
    /// <param name="version">The version.</param>
    /// <param name="run">The run, or <c>null</c> without a run identity.</param>
    /// <param name="markerId">The marker's object as <c>vnr conclude</c> reported it, or <c>null</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The outcome.</returns>
    /// <exception cref="ReleaseStoreException">git failed.</exception>
    Task<AbandonResult> AbandonAsync(NuGetVersion version, RunIdentity? run, string? markerId, CancellationToken cancellationToken);

    /// <summary>Lists the local refs <see cref="SyncAsync"/> brings in line, with their objects, whether or not they hold a version.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The objects by full ref name.</returns>
    /// <exception cref="ReleaseStoreException">git failed.</exception>
    Task<IReadOnlyDictionary<string, string>> LocalRefsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Reads every ref that is named as a release tag or a pending marker, with what its object says. Reading the
    /// remote changes no local ref: only objects are fetched.
    /// </summary>
    /// <param name="source">The local refs, or the remote's alone.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The refs.</returns>
    /// <exception cref="ReleaseStoreException">git failed, or the remote couldn't be read.</exception>
    Task<IReadOnlyList<StoredRef>> InspectAsync(ReleaseSource source, CancellationToken cancellationToken);

    /// <summary>Creates the release tag of a version that wasn't released by a pipeline, unless the version is taken.</summary>
    /// <param name="version">The version, stable.</param>
    /// <param name="commit">The commit's full name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The outcome.</returns>
    /// <exception cref="ReleaseStoreException">git failed.</exception>
    Task<CreateTagResult> CreateTagAsync(NuGetVersion version, string commit, CancellationToken cancellationToken);
}
