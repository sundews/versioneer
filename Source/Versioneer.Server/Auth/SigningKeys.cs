// --------------------------------------------------------------------------------------------------------------------
// <copyright file="SigningKeys.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Auth;

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;

/// <summary>
/// The keys that sign Versioneer's access tokens (plan §12.1). Every instance loads the same key from shared
/// configuration. The JWKS publishes the current and the next key, so a rotation needs no downtime: publish the next
/// key, wait for caches to refresh, then make it current. The keys live as long as the process and aren't disposed:
/// IdentityModel may keep signature providers for them.
/// </summary>
internal sealed class SigningKeys
{
    private SigningKeys(ECDsa current, ECDsa? next, bool isEphemeral)
    {
        this.IsEphemeral = isEphemeral;
        this.Current = new ECDsaSecurityKey(current) { KeyId = EcKeys.Thumbprint(current), CryptoProviderFactory = NoCache() };
        this.Next = next == null ? null : new ECDsaSecurityKey(next) { KeyId = EcKeys.Thumbprint(next), CryptoProviderFactory = NoCache() };
        this.Jwks = CreateJwks(this.ValidationKeys);
    }

    /// <summary>Gets the key that signs new tokens.</summary>
    public ECDsaSecurityKey Current { get; }

    /// <summary>Gets the next key, if one is configured.</summary>
    public ECDsaSecurityKey? Next { get; }

    /// <summary>Gets a value indicating whether the key was generated at start-up (development only; tokens don't survive a restart or work across instances).</summary>
    public bool IsEphemeral { get; }

    /// <summary>Gets the keys tokens are validated with.</summary>
    public IReadOnlyList<SecurityKey> ValidationKeys => this.Next == null ? [this.Current] : [this.Current, this.Next];

    /// <summary>Gets the JWKS document.</summary>
    public string Jwks { get; }

    /// <summary>Loads the keys from the settings, or generates one in development.</summary>
    /// <param name="settings">The settings.</param>
    /// <param name="isDevelopment">Whether the server runs in development.</param>
    /// <returns>The keys.</returns>
    /// <exception cref="InvalidOperationException">No key is configured outside development.</exception>
    public static SigningKeys Load(AuthSettings settings, bool isDevelopment)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.SigningKey == null)
        {
            if (!isDevelopment)
            {
                throw new InvalidOperationException(
                    "Set Versioneer:Auth:SigningKey to an ECDSA P-256 private key (PEM, or a path to it). " +
                    "Every instance needs the same key. Create one with: openssl ecparam -name prime256v1 -genkey -noout | openssl pkcs8 -topk8 -nocrypt");
            }

            return new SigningKeys(ECDsa.Create(ECCurve.NamedCurves.nistP256), null, true);
        }

        return new SigningKeys(LoadPrivate(settings.SigningKey), settings.NextSigningKey == null ? null : LoadPrivate(settings.NextSigningKey), false);
    }

    private static CryptoProviderFactory NoCache() => new() { CacheSignatureProviders = false };

    private static ECDsa LoadPrivate(string pemOrPath)
    {
        var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(EcKeys.ReadPem(pemOrPath));
        if (ecdsa.KeySize != 256)
        {
            throw new InvalidOperationException("The signing key must be an ECDSA P-256 key.");
        }

        return ecdsa;
    }

    private static string CreateJwks(IReadOnlyList<SecurityKey> keys)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("keys");
            foreach (var key in keys)
            {
                var parameters = ((ECDsaSecurityKey)key).ECDsa.ExportParameters(false);
                writer.WriteStartObject();
                writer.WriteString("kty", "EC");
                writer.WriteString("crv", "P-256");
                writer.WriteString("use", "sig");
                writer.WriteString("alg", SecurityAlgorithms.EcdsaSha256);
                writer.WriteString("kid", key.KeyId);
                writer.WriteString("x", Base64UrlEncoder.Encode(parameters.Q.X!));
                writer.WriteString("y", Base64UrlEncoder.Encode(parameters.Q.Y!));
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
