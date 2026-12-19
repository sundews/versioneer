// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedCredentialCache.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Feeds;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Versioneer.Feeds.Http;
using Versioneer.Infrastructure.Feeds;

/// <summary>
/// The credentials the server's <see cref="FeedClient"/> sends (ADR 0018): every stored credential, decrypted and kept
/// in memory for a minute, or until the API changes one on this instance. <see cref="LoadAsync"/> refreshes them
/// before a feed is read, so <see cref="HeaderFor"/>, which the client calls for every request and redirect, never
/// waits for the database. A credential that can't be decrypted is skipped with a warning; its feed then answers 401.
/// When they were last used is recorded at most once a minute, best effort.
/// </summary>
internal sealed partial class FeedCredentialCache : IFeedCredentials, IDisposable
{
    /// <summary>How long decrypted credentials are kept, and how often their use is recorded.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

    private readonly FeedCredentialStore store;
    private readonly FeedCredentialKeys keys;
    private readonly ILogger logger;
    private readonly TimeProvider time;
    private readonly SemaphoreSlim loading = new(1, 1);
    private readonly ConcurrentDictionary<long, byte> used = new();
    private Snapshot? snapshot;
    private long generation;
    private long lastRecorded;

    /// <summary>Initializes a new instance of the <see cref="FeedCredentialCache"/> class.</summary>
    /// <param name="store">The stored credentials.</param>
    /// <param name="keys">The keys that decrypt them.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="time">The clock.</param>
    public FeedCredentialCache(FeedCredentialStore store, FeedCredentialKeys keys, ILogger<FeedCredentialCache> logger, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(time);
        this.store = store;
        this.keys = keys;
        this.logger = logger;
        this.time = time;
    }

    /// <summary>Gets the credentials in memory, for tests.</summary>
    internal IReadOnlyList<FeedCredential> Loaded => Volatile.Read(ref this.snapshot)?.Credentials ?? [];

    /// <summary>Loads and decrypts the stored credentials, unless the ones in memory are less than a minute old and unchanged.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        if (!this.keys.IsEnabled || this.IsFresh(Volatile.Read(ref this.snapshot)))
        {
            return;
        }

        await this.loading.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (this.IsFresh(Volatile.Read(ref this.snapshot)))
            {
                return;
            }

            // Read before loading: a change made while loading makes this snapshot stale at once.
            var loadedGeneration = Interlocked.Read(ref this.generation);
            var stored = await this.store.ListAsync(cancellationToken).ConfigureAwait(false);
            var credentials = new List<FeedCredential>();
            var ids = new Dictionary<FeedCredential, long>(ReferenceEqualityComparer.Instance);
            foreach (var row in stored)
            {
                if (this.Decrypt(row) is { } credential)
                {
                    credentials.Add(credential);
                    ids[credential] = row.Id;
                }
            }

            Volatile.Write(ref this.snapshot, new Snapshot([.. credentials], ids, loadedGeneration, this.time.GetTimestamp()));
        }
        finally
        {
            this.loading.Release();
        }
    }

    /// <inheritdoc/>
    public AuthenticationHeaderValue? HeaderFor(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var current = Volatile.Read(ref this.snapshot);
        if (current == null || FeedCredential.Find(current.Credentials, uri) is not { } credential)
        {
            return null;
        }

        this.used.TryAdd(current.Ids[credential], 0);
        return credential.Header();
    }

    /// <summary>Forgets the credentials in memory, so the next read loads them again: after this instance changed one.</summary>
    public void Invalidate() => Interlocked.Increment(ref this.generation);

    /// <summary>
    /// Records when the credentials sent since the last time were used: the first time at once, then at most once a
    /// minute. Best effort: a failure is logged, and the next time records them.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task RecordUseAsync(CancellationToken cancellationToken)
    {
        if (this.used.IsEmpty)
        {
            return;
        }

        var last = Interlocked.Read(ref this.lastRecorded);
        var now = this.time.GetTimestamp();
        if ((last != 0 && this.time.GetElapsedTime(last, now) < Lifetime) || Interlocked.CompareExchange(ref this.lastRecorded, now, last) != last)
        {
            return;
        }

        var ids = this.used.Keys.ToArray();
        foreach (var id in ids)
        {
            this.used.TryRemove(id, out _);
        }

        try
        {
            await this.store.MarkUsedAsync(ids, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is DbException or OperationCanceledException)
        {
            // Recorded the next time; a read that was cancelled ends as it would have anyway.
            foreach (var id in ids)
            {
                this.used.TryAdd(id, 0);
            }

            if (exception is DbException)
            {
                LogRecordFailed(this.logger, exception.Message);
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose() => this.loading.Dispose();

    [LoggerMessage(Level = LogLevel.Warning, Message = "The feed credential {Id} for {Prefix} is skipped: {Reason}. Its feeds are read without it; set it again with PUT /v1/feed-credentials.")]
    private static partial void LogSkipped(ILogger logger, long id, string prefix, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "When feed credentials were last used couldn't be recorded: {Reason}")]
    private static partial void LogRecordFailed(ILogger logger, string reason);

    private bool IsFresh(Snapshot? current) =>
        current != null
        && current.Generation == Interlocked.Read(ref this.generation)
        && this.time.GetElapsedTime(current.LoadedAt) < Lifetime;

    private FeedCredential? Decrypt(StoredFeedCredential row)
    {
        if (!Uri.TryCreate(row.Prefix, UriKind.Absolute, out var prefix))
        {
            LogSkipped(this.logger, row.Id, row.Prefix, "its prefix isn't an absolute URL");
            return null;
        }

        if (!this.keys.TryDecrypt(row.Prefix, row.Secret.Span, row.KeyId, out var secret, out var error))
        {
            LogSkipped(this.logger, row.Id, row.Prefix, error);
            return null;
        }

        var credential = new FeedCredential(prefix, row.Scheme, row.Username, secret);
        try
        {
            _ = credential.Header();
            return credential;
        }
        catch (FormatException)
        {
            LogSkipped(this.logger, row.Id, row.Prefix, "its secret can't be sent in an Authorization header");
            return null;
        }
    }

    private sealed record Snapshot(FeedCredential[] Credentials, Dictionary<FeedCredential, long> Ids, long Generation, long LoadedAt);
}
