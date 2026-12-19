// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedCredential.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds.Http;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http.Headers;
using System.Text;

/// <summary>
/// A credential for the feeds under a URL prefix (ADR 0018): the same scheme, host and port, and a path that is the
/// prefix's path or below it, at a <c>/</c>.
/// </summary>
/// <param name="Prefix">The URL prefix, e.g. <c>https://pkgs.dev.azure.com/acme/</c>.</param>
/// <param name="Scheme">How it is sent: <see cref="Basic"/>, <see cref="Bearer"/> or <see cref="Token"/>.</param>
/// <param name="Username">The user name, for <see cref="Basic"/>.</param>
/// <param name="Secret">The password or token.</param>
public sealed record FeedCredential(Uri Prefix, string Scheme, string? Username, string Secret)
{
    /// <summary>HTTP Basic: the user name and the password or token (NuGet feeds: Azure Artifacts, GitHub Packages, ...).</summary>
    public const string Basic = "basic";

    /// <summary><c>Authorization: Bearer &lt;token&gt;</c> (npm registries).</summary>
    public const string Bearer = "bearer";

    /// <summary><c>Authorization: &lt;token&gt;</c>, the token as it is (Cargo registries).</summary>
    public const string Token = "token";

    /// <summary>The longest secret taken.</summary>
    public const int MaxSecretLength = 8192;

    /// <summary>Gets the schemes.</summary>
    public static IReadOnlyList<string> Schemes { get; } = [Basic, Bearer, Token];

    /// <summary>
    /// Checks that a secret can be sent with a scheme: at most <see cref="MaxSecretLength"/> characters, no control
    /// characters, and for <see cref="Bearer"/> and <see cref="Token"/>, which send it as it is, printable ASCII only (a
    /// token also without spaces). The reason never contains the secret.
    /// </summary>
    /// <param name="scheme">The scheme.</param>
    /// <param name="secret">The secret.</param>
    /// <param name="reason">Why it can't be sent.</param>
    /// <returns><c>true</c> if it can be sent.</returns>
    public static bool IsSendable(string scheme, string secret, [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? reason)
    {
        ArgumentNullException.ThrowIfNull(secret);
        reason = null;
        if (secret.Length == 0)
        {
            reason = "it is empty";
        }
        else if (secret.Length > MaxSecretLength)
        {
            reason = $"it is longer than {MaxSecretLength} characters";
        }
        else if (secret.Any(char.IsControl))
        {
            reason = "it has a line break or another control character";
        }
        else if (scheme != Basic && secret.Any(x => x is < ' ' or > '~'))
        {
            reason = $"a {scheme} credential is sent as it is, so it must be printable ASCII";
        }
        else if (scheme == Token && secret.Contains(' ', StringComparison.Ordinal))
        {
            reason = "a token credential is sent as the whole Authorization header, so it can't have a space";
        }

        if (reason == null && scheme == Token)
        {
            try
            {
                _ = new AuthenticationHeaderValue(secret);
            }
            catch (FormatException)
            {
                reason = "it has a character an Authorization header can't carry as a token";
            }
        }

        return reason == null;
    }

    /// <summary>Gets the credentials of a fixed list: for a URL, the one with the longest covering prefix.</summary>
    /// <param name="credentials">The credentials to choose from.</param>
    /// <returns>The credentials, for a <see cref="FeedClient"/>.</returns>
    public static IFeedCredentials Of(IEnumerable<FeedCredential> credentials) => new List(credentials);

    /// <summary>Finds the credential with the longest prefix that covers a URL.</summary>
    /// <param name="credentials">The credentials.</param>
    /// <param name="uri">The URL.</param>
    /// <returns>The credential, or <c>null</c>.</returns>
    public static FeedCredential? Find(IEnumerable<FeedCredential> credentials, Uri uri) =>
        credentials.Where(x => x.Covers(uri)).MaxBy(x => x.Prefix.AbsolutePath.Length);

    /// <summary>Gets a value indicating whether the credential covers a URL.</summary>
    /// <param name="uri">The URL.</param>
    /// <returns><c>true</c> if it does.</returns>
    public bool Covers(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri
            || !string.Equals(uri.Scheme, this.Prefix.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.IdnHost, this.Prefix.IdnHost, StringComparison.OrdinalIgnoreCase)
            || uri.Port != this.Prefix.Port)
        {
            return false;
        }

        var prefix = this.Prefix.AbsolutePath.EndsWith('/') ? this.Prefix.AbsolutePath : this.Prefix.AbsolutePath + "/";
        var path = uri.AbsolutePath;
        return path.StartsWith(prefix, StringComparison.Ordinal) || path + "/" == prefix;
    }

    /// <summary>Gets the Authorization header.</summary>
    /// <returns>The header.</returns>
    public AuthenticationHeaderValue Header() => this.Scheme switch
    {
        Basic => new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{this.Username}:{this.Secret}"))),
        Bearer => new AuthenticationHeaderValue("Bearer", this.Secret),
        _ => new AuthenticationHeaderValue(this.Secret),
    };

    /// <inheritdoc/>
    public override string ToString() => $"{this.Prefix} ({this.Scheme}{(this.Username == null ? string.Empty : ", " + this.Username)})";

    private sealed class List(IEnumerable<FeedCredential> credentials) : IFeedCredentials
    {
        private readonly FeedCredential[] credentials = [.. credentials];

        public AuthenticationHeaderValue? HeaderFor(Uri uri) => Find(this.credentials, uri)?.Header();
    }
}
