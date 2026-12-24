// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Credentials.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Auth;

using System;

/// <summary>
/// How <c>vnr</c> authenticates. Secrets come from environment variables, never from the command line, where they
/// would end up in CI logs and shell history. In order: the server's admin key
/// (<c>VERSIONEER_KEY_ID</c> with <c>VERSIONEER_PRIVATE_KEY</c>, PEM text or a file; <c>--key-id</c> and
/// <c>--private-key &lt;file&gt;</c> for local use), an access token (<c>VERSIONEER_TOKEN</c>), then the CI job's OIDC
/// token for trusted publishing (plan §7.1). The admin key can't take a package's lease, so CI builds don't set it.
/// </summary>
/// <param name="AccessToken">An access token.</param>
/// <param name="KeyId">The key ID: <c>admin</c>, the only one the server knows.</param>
/// <param name="PrivateKey">The private key: PEM text or a file.</param>
/// <param name="IdToken">Where the CI job's OIDC token comes from, or <c>null</c>.</param>
/// <param name="Hint">What to set up when the server asks for credentials and there are none.</param>
internal sealed record Credentials(string? AccessToken, string? KeyId, string? PrivateKey, IdTokenSource? IdToken = null, string? Hint = null)
{
    /// <summary>The environment variable holding an access token.</summary>
    public const string TokenVariable = "VERSIONEER_TOKEN";

    /// <summary>The environment variable holding the key ID (<c>admin</c>).</summary>
    public const string KeyIdVariable = "VERSIONEER_KEY_ID";

    /// <summary>The environment variable holding the private key: PEM text or a file.</summary>
    public const string PrivateKeyVariable = "VERSIONEER_PRIVATE_KEY";

    /// <summary>Gets a value indicating whether there are no credentials (anonymous access).</summary>
    public bool IsAnonymous => this.AccessToken == null && this.KeyId == null && this.IdToken == null;

    /// <summary>Resolves the credentials from the options and the environment.</summary>
    /// <param name="keyId">The <c>--key-id</c> option.</param>
    /// <param name="privateKeyPath">The <c>--private-key</c> option.</param>
    /// <param name="environment">Reads an environment variable.</param>
    /// <returns>The credentials.</returns>
    /// <exception cref="FormatException">Only half of a key was given.</exception>
    public static Credentials Resolve(string? keyId, string? privateKeyPath, Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        string? Get(string name) => environment(name) is { Length: > 0 } value ? value : null;
        keyId ??= Get(KeyIdVariable);
        var privateKey = privateKeyPath ?? Get(PrivateKeyVariable);
        if (keyId != null || privateKey != null)
        {
            if (keyId == null || privateKey == null)
            {
                throw new FormatException($"A key needs both its ID ({KeyIdVariable} or --key-id) and its private key ({PrivateKeyVariable} or --private-key).");
            }

            return new Credentials(null, keyId, privateKey);
        }

        if (Get(TokenVariable) is { } token)
        {
            return new Credentials(token, null, null);
        }

        if (IdTokenSource.Detect(environment) is { } idToken)
        {
            return new Credentials(null, null, null, idToken);
        }

        var hint = Get("GITHUB_ACTIONS") == "true"
            ? $"For trusted publishing, give the job 'permissions: id-token: write'; an admin command needs the server's admin key instead ({KeyIdVariable} = admin and {PrivateKeyVariable})."
            : $"Use trusted publishing from CI (plan §7.1), or, for an admin command, the server's admin key ({KeyIdVariable} = admin and {PrivateKeyVariable}).";
        return new Credentials(null, null, null, null, hint);
    }
}
