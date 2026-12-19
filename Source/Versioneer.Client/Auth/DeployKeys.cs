// --------------------------------------------------------------------------------------------------------------------
// <copyright file="DeployKeys.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Auth;

using System;
using System.Buffers.Text;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>
/// Deploy keys (plan §7.2, ADR 0012): ECDSA P-256 key pairs, and the ES256 client assertions (RFC 7523) signed with
/// them. The bootstrap admin key works the same way, with the key ID <c>admin</c>.
/// </summary>
internal static class DeployKeys
{
    /// <summary>How long an assertion is valid; the server accepts at most five minutes.</summary>
    public static readonly TimeSpan AssertionLifetime = TimeSpan.FromSeconds(60);

    /// <summary>Creates a key pair.</summary>
    /// <returns>The private key (PKCS#8 PEM) and the public key (SubjectPublicKeyInfo PEM).</returns>
    public static (string PrivateKeyPem, string PublicKeyPem) Generate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key.ExportPkcs8PrivateKeyPem(), key.ExportSubjectPublicKeyInfoPem());
    }

    /// <summary>Loads a P-256 private key from PEM text, or from a file when the value isn't PEM.</summary>
    /// <param name="pemOrPath">PEM text or a file path.</param>
    /// <returns>The key.</returns>
    /// <exception cref="FormatException">It isn't a P-256 private key.</exception>
    public static ECDsa LoadPrivateKey(string pemOrPath)
    {
        ArgumentNullException.ThrowIfNull(pemOrPath);
        var pem = pemOrPath.TrimStart().StartsWith("-----BEGIN", StringComparison.Ordinal) ? pemOrPath : File.ReadAllText(pemOrPath);
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(pem);
            var parameters = key.ExportParameters(true);
            if (parameters.D == null || key.KeySize != 256)
            {
                throw new FormatException("The deploy key must be an ECDSA P-256 private key.");
            }

            return key;
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException)
        {
            key.Dispose();
            throw new FormatException($"The deploy key isn't a PEM ECDSA P-256 private key: {exception.Message}", exception);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>Signs a client assertion: <c>kid</c> = <c>iss</c> = <c>sub</c> = the key ID, <c>aud</c> = the token URL.</summary>
    /// <param name="key">The private key.</param>
    /// <param name="keyId">The key ID (<c>dk_…</c> or <c>admin</c>).</param>
    /// <param name="audience">The token endpoint's URL.</param>
    /// <param name="runId">The CI run's ID, so a re-run gets the same version (plan §3.4).</param>
    /// <param name="gitRef">The git ref, recorded with the token.</param>
    /// <param name="now">The current time.</param>
    /// <returns>The compact JWS.</returns>
    public static string CreateAssertion(ECDsa key, string keyId, string audience, string? runId, string? gitRef, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(key);
        var issuedAt = now.ToUnixTimeSeconds();
        var header = Json(writer =>
        {
            writer.WriteString("alg", "ES256");
            writer.WriteString("typ", "JWT");
            writer.WriteString("kid", keyId);
        });
        var payload = Json(writer =>
        {
            writer.WriteString("iss", keyId);
            writer.WriteString("sub", keyId);
            writer.WriteString("aud", audience);
            writer.WriteNumber("iat", issuedAt);
            writer.WriteNumber("nbf", issuedAt);
            writer.WriteNumber("exp", issuedAt + (long)AssertionLifetime.TotalSeconds);
            writer.WriteString("jti", Guid.NewGuid().ToString("N"));
            if (runId != null)
            {
                writer.WriteString("run_id", runId);
            }

            if (gitRef != null)
            {
                writer.WriteString("ref", gitRef);
            }
        });
        var signingInput = $"{Base64Url.EncodeToString(header)}.{Base64Url.EncodeToString(payload)}";
        var signature = key.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{signingInput}.{Base64Url.EncodeToString(signature)}";
    }

    private static byte[] Json(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }
}
