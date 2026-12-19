// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TestKeys.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

/// <summary>Keys generated for the test run: the server's signing key, the bootstrap admin key, and deploy keys.</summary>
public static class TestKeys
{
    /// <summary>Gets the server's token-signing key, shared by all instances of a test, as PEM.</summary>
    public static string SigningKeyPem { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportPkcs8PrivateKeyPem();

    /// <summary>Gets the bootstrap admin's key pair.</summary>
    public static ECDsa Admin { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>Gets the admin's public key as PEM.</summary>
    public static string AdminPublicKeyPem => Admin.ExportSubjectPublicKeyInfoPem();

    /// <summary>Creates a client assertion (RFC 7523) the way <c>vnr</c> signs one.</summary>
    /// <param name="key">The private key.</param>
    /// <param name="keyId">The key ID: <c>admin</c> or a deploy key ID.</param>
    /// <param name="audience">The token endpoint URL.</param>
    /// <param name="runId">The CI run ID, or <c>null</c>.</param>
    /// <param name="lifetime">How long it lives; the default is 60 seconds.</param>
    /// <returns>The assertion.</returns>
    public static string Assertion(ECDsa key, string keyId, string audience, string? runId = null, TimeSpan? lifetime = null)
    {
        var claims = new Dictionary<string, object>
        {
            [JwtRegisteredClaimNames.Sub] = keyId,
            [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString("N"),
        };
        if (runId != null)
        {
            claims["run_id"] = runId;
        }

        var now = DateTime.UtcNow;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = keyId,
            Audience = audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now + (lifetime ?? TimeSpan.FromSeconds(60)),
            Claims = claims,
            SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(key) { KeyId = keyId }, SecurityAlgorithms.EcdsaSha256),
        });
    }
}
