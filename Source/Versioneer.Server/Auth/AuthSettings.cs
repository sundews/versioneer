// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AuthSettings.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Auth;

using System;
using Microsoft.Extensions.Configuration;

/// <summary>Authentication settings, from configuration.</summary>
/// <param name="PublicUrl">The server's public base URL (<c>Versioneer:PublicUrl</c>), or <c>null</c> to use each request's own URL.</param>
/// <param name="SigningKey">The PEM, or a path to it, of the key that signs access tokens (<c>Versioneer:Auth:SigningKey</c>).</param>
/// <param name="NextSigningKey">The next signing key, published in the JWKS ahead of a rotation (<c>Versioneer:Auth:NextSigningKey</c>).</param>
/// <param name="AdminPublicKey">The bootstrap admin's public key (<c>Versioneer:Admin:PublicKey</c>), or <c>null</c>.</param>
/// <param name="AllowAnonymous">Development only: serve every request without a token, with the admin's access (<c>Versioneer:Api:AllowAnonymous</c>).</param>
internal sealed record AuthSettings(string? PublicUrl, string? SigningKey, string? NextSigningKey, string? AdminPublicKey, bool AllowAnonymous)
{
    /// <summary>The audience of Versioneer's access tokens.</summary>
    public const string ApiAudience = "versioneer-api";

    /// <summary>The key ID and subject the bootstrap admin signs its assertions with.</summary>
    public const string AdminKeyId = "admin";

    /// <summary>How long an access token lasts (plan §7).</summary>
    public static readonly TimeSpan AccessTokenLifetime = TimeSpan.FromMinutes(15);

    /// <summary>The longest a client assertion may live, from <c>iat</c> to <c>exp</c>.</summary>
    public static readonly TimeSpan MaxAssertionLifetime = TimeSpan.FromMinutes(5);

    /// <summary>Gets the issuer of access tokens: the public URL, or <c>versioneer</c>.</summary>
    public string Issuer => this.PublicUrl?.TrimEnd('/') ?? "versioneer";

    /// <summary>Reads the settings.</summary>
    /// <param name="configuration">The configuration.</param>
    /// <returns>The settings.</returns>
    public static AuthSettings From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return new AuthSettings(
            Empty(configuration["Versioneer:PublicUrl"]),
            Empty(configuration["Versioneer:Auth:SigningKey"]),
            Empty(configuration["Versioneer:Auth:NextSigningKey"]),
            Empty(configuration["Versioneer:Admin:PublicKey"]),
            configuration.GetValue("Versioneer:Api:AllowAnonymous", false));
    }

    private static string? Empty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
