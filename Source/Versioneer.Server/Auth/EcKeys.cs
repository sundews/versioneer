// --------------------------------------------------------------------------------------------------------------------
// <copyright file="EcKeys.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Auth;

using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;

/// <summary>
/// ECDSA P-256 keys (plan §7.2): parses public keys in the formats deploy keys accept, and computes the RFC 7638
/// thumbprint used as a key ID.
/// </summary>
internal static class EcKeys
{
    private const string P256Oid = "1.2.840.10045.3.1.7";
    private const string OpenSshKeyType = "ecdsa-sha2-nistp256";

    /// <summary>
    /// Parses a P-256 public key: PEM (<c>-----BEGIN PUBLIC KEY-----</c>, from <c>vnr deploy-key generate</c> or
    /// <c>openssl</c>), an OpenSSH line (<c>ecdsa-sha2-nistp256 AAAA… comment</c>, from <c>ssh-keygen -t ecdsa</c>), or
    /// a base64 SubjectPublicKeyInfo.
    /// </summary>
    /// <param name="value">The key.</param>
    /// <param name="subjectPublicKeyInfo">The key as a DER SubjectPublicKeyInfo.</param>
    /// <param name="error">Why it was rejected.</param>
    /// <returns><c>true</c> if it is a P-256 public key.</returns>
    public static bool TryParsePublicKey(string? value, [NotNullWhen(true)] out byte[]? subjectPublicKeyInfo, [NotNullWhen(false)] out string? error)
    {
        subjectPublicKeyInfo = null;
        error = "The public key must be an ECDSA P-256 key: PEM, an OpenSSH 'ecdsa-sha2-nistp256' line, or base64 SubjectPublicKeyInfo.";
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        using var ecdsa = ECDsa.Create();
        try
        {
            if (trimmed.StartsWith("-----BEGIN", StringComparison.Ordinal))
            {
                ecdsa.ImportFromPem(trimmed);
            }
            else if (trimmed.StartsWith(OpenSshKeyType + " ", StringComparison.Ordinal))
            {
                ecdsa.ImportParameters(ParseOpenSsh(trimmed));
            }
            else
            {
                ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(trimmed), out _);
            }
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or ArgumentException or InvalidDataException)
        {
            return false;
        }

        var parameters = ecdsa.ExportParameters(false);
        if (parameters.Curve.Oid?.Value != P256Oid && parameters.Curve.Oid?.FriendlyName is not ("nistP256" or "ECDSA_P256"))
        {
            error = "Only ECDSA P-256 keys are supported (plan §7.2).";
            return false;
        }

        subjectPublicKeyInfo = ecdsa.ExportSubjectPublicKeyInfo();
        error = null;
        return true;
    }

    /// <summary>Loads a key from a PEM string, or from a file when the value isn't PEM.</summary>
    /// <param name="pemOrPath">PEM text or a file path.</param>
    /// <returns>The PEM text.</returns>
    public static string ReadPem(string pemOrPath)
    {
        ArgumentNullException.ThrowIfNull(pemOrPath);
        return pemOrPath.TrimStart().StartsWith("-----BEGIN", StringComparison.Ordinal) ? pemOrPath : File.ReadAllText(pemOrPath);
    }

    /// <summary>Creates a security key for a stored SubjectPublicKeyInfo.</summary>
    /// <param name="subjectPublicKeyInfo">The key, base64.</param>
    /// <param name="keyId">The key ID.</param>
    /// <returns>The key.</returns>
    public static ECDsaSecurityKey PublicSecurityKey(string subjectPublicKeyInfo, string keyId)
    {
        var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(subjectPublicKeyInfo), out _);

        // IdentityModel caches signature providers process-wide by key ID by default. Keys made per request would fill
        // that cache, and a cached provider could outlive its key, so these keys don't use it.
        return new ECDsaSecurityKey(ecdsa) { KeyId = keyId, CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false } };
    }

    /// <summary>Computes the RFC 7638 JWK thumbprint (SHA-256, base64url) of a P-256 key.</summary>
    /// <param name="ecdsa">The key.</param>
    /// <returns>The thumbprint.</returns>
    public static string Thumbprint(ECDsa ecdsa)
    {
        ArgumentNullException.ThrowIfNull(ecdsa);
        var parameters = ecdsa.ExportParameters(false);
        var canonical = $$"""{"crv":"P-256","kty":"EC","x":"{{Base64UrlEncoder.Encode(parameters.Q.X!)}}","y":"{{Base64UrlEncoder.Encode(parameters.Q.Y!)}}"}""";
        return Base64UrlEncoder.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static ECParameters ParseOpenSsh(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var blob = Convert.FromBase64String(parts[1]).AsSpan();
        var keyType = ReadString(ref blob);
        var curve = ReadString(ref blob);
        var point = ReadString(ref blob);
        if (Encoding.ASCII.GetString(keyType) != OpenSshKeyType || Encoding.ASCII.GetString(curve) != "nistp256" || point.Length != 65 || point[0] != 0x04)
        {
            throw new FormatException("Not an OpenSSH P-256 key.");
        }

        return new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = point[1..33].ToArray(), Y = point[33..].ToArray() },
        };
    }

    private static ReadOnlySpan<byte> ReadString(ref Span<byte> data)
    {
        var length = (int)BinaryPrimitives.ReadUInt32BigEndian(data);
        var value = data.Slice(4, length);
        data = data[(4 + length)..];
        return value;
    }
}
