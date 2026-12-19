// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedCredentialKeys.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Feeds;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;

/// <summary>
/// The keys feed credentials are encrypted with (ADR 0018): <c>Versioneer:Feeds:CredentialKey</c> encrypts and
/// decrypts, <c>Versioneer:Feeds:PreviousCredentialKeys:n</c> only decrypt, during a key change. AES-256-GCM, a random
/// 12-byte nonce for each secret, a 16-byte tag, and the credential's canonical prefix as associated data, so a secret
/// can't be moved to another prefix. A stored secret is the nonce, the ciphertext and the tag; its row keeps the ID of
/// the key, the first 8 bytes of the key's SHA-256 in lower-case hex. Without a key, the server stores no credentials.
/// </summary>
internal sealed class FeedCredentialKeys
{
    /// <summary>The configuration key of the current key.</summary>
    public const string CredentialKeyName = FeedSettings.Section + ":CredentialKey";

    /// <summary>The configuration key of the previous keys, a list.</summary>
    public const string PreviousKeysName = FeedSettings.Section + ":PreviousCredentialKeys";

    /// <summary>The length of a key, in bytes.</summary>
    public const int KeySize = 32;

    /// <summary>The length of a nonce, in bytes.</summary>
    public const int NonceSize = 12;

    /// <summary>The length of a tag, in bytes.</summary>
    public const int TagSize = 16;

    private const int MaxFileSize = 4096;

    private readonly Key? current;
    private readonly IReadOnlyList<Key> keys;

    /// <summary>Initializes a new instance of the <see cref="FeedCredentialKeys"/> class.</summary>
    /// <param name="current">The key new secrets are encrypted with, or <c>null</c> when credentials aren't enabled.</param>
    /// <param name="previous">Keys that only decrypt.</param>
    public FeedCredentialKeys(ReadOnlySpan<byte> current, IEnumerable<byte[]>? previous = null)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(current.Length, KeySize, nameof(current));
        this.current = new Key(current.ToArray());
        this.keys = [this.current, .. (previous ?? []).Select(x => new Key(x)).Where(x => x.Id != this.current.Id)];
    }

    private FeedCredentialKeys()
    {
        this.keys = [];
    }

    /// <summary>Gets the keys of a server that stores no credentials.</summary>
    public static FeedCredentialKeys Disabled { get; } = new();

    /// <summary>Gets the message for a request while credentials aren't enabled, saying how to enable them.</summary>
    public static string DisabledMessage =>
        $"Feed credentials aren't enabled on this server. To enable them, set {CredentialKeyName} to 32 random bytes in base64 " +
        "(e.g. from 'openssl rand -base64 32'), or to a path to a file holding them, on every instance.";

    /// <summary>Gets a value indicating whether feed credentials are enabled: a current key is configured.</summary>
    public bool IsEnabled => this.current != null;

    /// <summary>Gets the ID of the current key, or <c>null</c> when credentials aren't enabled.</summary>
    public string? CurrentKeyId => this.current?.Id;

    /// <summary>
    /// Reads the keys: <c>CredentialKey</c> and <c>PreviousCredentialKeys:n</c>, each 32 bytes in base64 or a path to a
    /// file holding them (base64, or the 32 bytes as they are).
    /// </summary>
    /// <param name="configuration">The configuration.</param>
    /// <returns>The keys; <see cref="Disabled"/> without a current key.</returns>
    /// <exception cref="InvalidOperationException">A key is invalid; the message names the setting, never the value.</exception>
    public static FeedCredentialKeys From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var previousSection = configuration.GetSection(PreviousKeysName);
        if (!string.IsNullOrWhiteSpace(previousSection.Value))
        {
            throw new InvalidOperationException(
                $"{PreviousKeysName} is a list: set {PreviousKeysName}:0, {PreviousKeysName}:1, … (Versioneer__Feeds__PreviousCredentialKeys__0 as an environment variable), not one value.");
        }

        var previous = previousSection.GetChildren()
            .Where(x => !string.IsNullOrWhiteSpace(x.Value))
            .Select(x => Read(x.Value!, $"{PreviousKeysName}:{x.Key}"))
            .ToList();
        var value = configuration[CredentialKeyName];
        if (string.IsNullOrWhiteSpace(value))
        {
            if (previous.Count > 0)
            {
                throw new InvalidOperationException($"{PreviousKeysName} only decrypt during a key change; set {CredentialKeyName} too.");
            }

            return Disabled;
        }

        return new FeedCredentialKeys(Read(value, CredentialKeyName), previous);
    }

    /// <summary>Gets a key's ID: the first 8 bytes of its SHA-256, lower-case hex.</summary>
    /// <param name="key">The key.</param>
    /// <returns>The ID.</returns>
    public static string IdOf(ReadOnlySpan<byte> key) => Convert.ToHexStringLower(SHA256.HashData(key)[..8]);

    /// <summary>Encrypts a secret with the current key, for a prefix.</summary>
    /// <param name="prefix">The credential's canonical prefix, the associated data.</param>
    /// <param name="secret">The secret.</param>
    /// <returns>The nonce, ciphertext and tag, and the key's ID.</returns>
    /// <exception cref="InvalidOperationException">Credentials aren't enabled.</exception>
    public (byte[] Sealed, string KeyId) Encrypt(string prefix, string secret)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentNullException.ThrowIfNull(secret);
        var key = this.current ?? throw new InvalidOperationException(DisabledMessage);
        var plaintext = Encoding.UTF8.GetBytes(secret);
        var result = new byte[NonceSize + plaintext.Length + TagSize];
        var nonce = result.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using (var aes = new AesGcm(key.Bytes, TagSize))
        {
            aes.Encrypt(nonce, plaintext, result.AsSpan(NonceSize, plaintext.Length), result.AsSpan(NonceSize + plaintext.Length), Encoding.UTF8.GetBytes(prefix));
        }

        CryptographicOperations.ZeroMemory(plaintext);
        return (result, key.Id);
    }

    /// <summary>Decrypts a stored secret with the configured key it was encrypted with.</summary>
    /// <param name="prefix">The credential's canonical prefix, the associated data.</param>
    /// <param name="sealedSecret">The nonce, ciphertext and tag.</param>
    /// <param name="keyId">The ID of the key it was encrypted with.</param>
    /// <param name="secret">The secret.</param>
    /// <param name="error">Why it can't be decrypted; never the secret.</param>
    /// <returns><c>true</c> if it was decrypted.</returns>
    public bool TryDecrypt(string prefix, ReadOnlySpan<byte> sealedSecret, string keyId, out string secret, out string error)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        secret = string.Empty;
        var key = this.keys.FirstOrDefault(x => x.Id == keyId);
        if (key == null)
        {
            error = $"it was encrypted with the key {keyId}, which isn't configured ({CredentialKeyName} or {PreviousKeysName})";
            return false;
        }

        if (sealedSecret.Length < NonceSize + TagSize)
        {
            error = "its stored secret is too short";
            return false;
        }

        var ciphertext = sealedSecret[NonceSize..^TagSize];
        var plaintext = new byte[ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key.Bytes, TagSize);
            aes.Decrypt(sealedSecret[..NonceSize], ciphertext, sealedSecret[^TagSize..], plaintext, Encoding.UTF8.GetBytes(prefix));
            secret = Encoding.UTF8.GetString(plaintext);
            error = string.Empty;
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            error = $"it doesn't decrypt with the key {keyId}: it was changed, or belongs to another prefix";
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>Reads a key from a setting: base64, or a path to a file holding the key in base64 or as it is.</summary>
    private static byte[] Read(string value, string setting)
    {
        var text = value.Trim();
        if (TryBase64(text, out var key))
        {
            return key;
        }

        string? reason = null;
        if (File.Exists(text))
        {
            var info = new FileInfo(text);
            if (info.Length > MaxFileSize)
            {
                reason = "the file it names is too large";
            }
            else
            {
                var bytes = File.ReadAllBytes(text);
                if (TryBase64(Encoding.UTF8.GetString(bytes).Trim(), out key))
                {
                    CryptographicOperations.ZeroMemory(bytes);
                    return key;
                }

                if (bytes.Length == KeySize)
                {
                    return bytes;
                }

                CryptographicOperations.ZeroMemory(bytes);
                reason = "the file it names doesn't hold 32 bytes, in base64 or as they are";
            }
        }

        throw new InvalidOperationException(
            $"{setting} must be 32 random bytes in base64 (e.g. from 'openssl rand -base64 32'), or a path to a file holding them; " +
            (reason ?? "it is neither") + ".");
    }

    private static bool TryBase64(string text, out byte[] key)
    {
        var buffer = new byte[KeySize + 3];
        if (text.Length is > 0 and <= 64 && Convert.TryFromBase64String(text, buffer, out var written) && written == KeySize)
        {
            key = buffer[..KeySize];
            CryptographicOperations.ZeroMemory(buffer);
            return true;
        }

        CryptographicOperations.ZeroMemory(buffer);
        key = [];
        return false;
    }

    private sealed class Key(byte[] bytes)
    {
        public byte[] Bytes { get; } = bytes.Length == KeySize ? bytes : throw new ArgumentException($"A key has {KeySize} bytes.", nameof(bytes));

        public string Id { get; } = IdOf(bytes);
    }
}
