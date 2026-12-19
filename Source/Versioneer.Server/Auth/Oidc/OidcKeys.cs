// --------------------------------------------------------------------------------------------------------------------
// <copyright file="OidcKeys.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Auth.Oidc;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.IdentityModel.Tokens;

/// <summary>
/// Caches the signing keys of the trusted OIDC issuers (plan §7.1), per instance (§12.1: it's only a cache). Keys are
/// read again after an hour, or sooner when a token names a key the cache doesn't have (the issuer rotated its keys),
/// at most every 30 seconds. If the issuer can't be reached, keys up to a day old are still used.
/// </summary>
internal sealed class OidcKeys : IDisposable
{
    /// <summary>How long keys are used before they are read again.</summary>
    public static readonly TimeSpan RefreshAfter = TimeSpan.FromHours(1);

    /// <summary>How long keys are still used while the issuer can't be reached.</summary>
    public static readonly TimeSpan UseStaleFor = TimeSpan.FromDays(1);

    /// <summary>The shortest time between two reads for an unknown key ID.</summary>
    public static readonly TimeSpan UnknownKeyInterval = TimeSpan.FromSeconds(30);

    private readonly HttpClient http;
    private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="OidcKeys"/> class.</summary>
    public OidcKeys()
    {
        // No redirects: the discovery document and the keys come from the configured URLs only.
        this.http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = 1024 * 1024,
        };
        this.http.DefaultRequestHeaders.UserAgent.ParseAdd("Versioneer");
    }

    /// <summary>Gets an issuer's signing keys.</summary>
    /// <param name="issuer">The issuer.</param>
    /// <param name="keyId">The token's <c>kid</c>, or <c>null</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The keys.</returns>
    /// <exception cref="OidcUnavailableException">The keys can't be read and none are cached.</exception>
    public async Task<IReadOnlyList<SecurityKey>> GetAsync(OidcIssuer issuer, string? keyId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        var entry = this.entries.GetOrAdd(issuer.Name, _ => new Entry());
        if (entry.Usable(keyId, DateTime.UtcNow) is { } cached)
        {
            return cached;
        }

        await entry.Lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTime.UtcNow;
            if (entry.Usable(keyId, now) is { } fresh)
            {
                return fresh;
            }

            if (entry.Keys != null && keyId != null && !entry.Keys.Any(x => x.KeyId == keyId))
            {
                entry.UnknownKeyReadAt = now;
            }

            try
            {
                entry.Keys = await this.ReadAsync(issuer, cancellationToken).ConfigureAwait(false);
                entry.ReadAt = now;
                entry.FailedAt = DateTime.MinValue;
                return entry.Keys;
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or ArgumentException or InvalidOperationException or IOException)
            {
                entry.FailedAt = now;
                if (entry.Keys != null && now - entry.ReadAt < UseStaleFor)
                {
                    return entry.Keys;
                }

                throw new OidcUnavailableException($"The signing keys of {issuer.Name} ({issuer.Issuer}) can't be read: {exception.Message}", exception);
            }
        }
        finally
        {
            entry.Lock.Release();
        }
    }

    /// <inheritdoc/>
    public void Dispose() => this.http.Dispose();

    private static string RequireString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw new InvalidOperationException($"The discovery document has no '{name}'.");

    private async Task<IReadOnlyList<SecurityKey>> ReadAsync(OidcIssuer issuer, CancellationToken cancellationToken)
    {
        string json;
        if (issuer.JwksFile != null)
        {
            json = await File.ReadAllTextAsync(issuer.JwksFile, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var jwksUri = issuer.JwksUri;
            if (jwksUri == null)
            {
                var discovery = await this.http.GetStringAsync(new Uri(issuer.Issuer + "/.well-known/openid-configuration"), cancellationToken).ConfigureAwait(false);
                using var document = JsonDocument.Parse(discovery);
                if (RequireString(document.RootElement, "issuer").TrimEnd('/') != issuer.Issuer)
                {
                    throw new InvalidOperationException("The discovery document names another issuer.");
                }

                jwksUri = RequireString(document.RootElement, "jwks_uri");
                if (!OidcSettings.IsAllowedUrl(jwksUri))
                {
                    throw new InvalidOperationException($"The jwks_uri {jwksUri} isn't https.");
                }
            }

            json = await this.http.GetStringAsync(new Uri(jwksUri), cancellationToken).ConfigureAwait(false);
        }

        var keys = new JsonWebKeySet(json).GetSigningKeys();
        return keys.Count > 0 ? [.. keys] : throw new InvalidOperationException("The key set has no signing keys.");
    }

    private sealed class Entry
    {
        public SemaphoreSlim Lock { get; } = new(1, 1);

        public IReadOnlyList<SecurityKey>? Keys { get; set; }

        public DateTime ReadAt { get; set; }

        public DateTime UnknownKeyReadAt { get; set; }

        public DateTime FailedAt { get; set; }

        public IReadOnlyList<SecurityKey>? Usable(string? keyId, DateTime now)
        {
            if (this.Keys == null || now - this.ReadAt >= UseStaleFor)
            {
                return null;
            }

            var known = keyId == null || this.Keys.Any(x => x.KeyId == keyId);
            if (known && now - this.ReadAt < RefreshAfter)
            {
                return this.Keys;
            }

            // After a failed read, keep using the cached keys for a while instead of waiting for the issuer on every
            // request. An unknown key ID is read again at once, but not more often than every 30 seconds, so tokens
            // with made-up key IDs can't make the server hammer the issuer.
            return now - this.FailedAt < UnknownKeyInterval || (!known && now - this.UnknownKeyReadAt < UnknownKeyInterval) ? this.Keys : null;
        }
    }
}
