// --------------------------------------------------------------------------------------------------------------------
// <copyright file="KeyCommands.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.Auth;

/// <summary><c>vnr key</c> and <c>vnr token</c> (plan §7.2).</summary>
internal static class KeyCommands
{
    /// <summary>Creates a key pair. The admin's private key stays with the admin; the server gets its public key.</summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <returns>The exit code.</returns>
    public static int Generate(CommandContext context, GenerateKeyOptions options)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        var privatePath = context.FullPath(options.Out + ".pem");
        var publicPath = context.FullPath(options.Out + ".pub");
        if (!options.Force && (File.Exists(privatePath) || File.Exists(publicPath)))
        {
            throw new FormatException($"{options.Out}.pem or {options.Out}.pub exists already. Use --force to overwrite.");
        }

        var (privateKey, publicKey) = KeyPairs.Generate();
        WritePrivate(privatePath, privateKey);
        File.WriteAllText(publicPath, publicKey);
        context.Error.WriteLine($"Wrote the private key to {options.Out}.pem and the public key to {options.Out}.pub.");
        context.Error.WriteLine($"For the server's admin, set Versioneer:Admin:PublicKey on the server to the contents of {options.Out}.pub, and use vnr's admin commands with --key-id admin --private-key {options.Out}.pem.");
        context.Error.WriteLine($"For the server's token signing, set Versioneer:Auth:SigningKey on the server to the contents of {options.Out}.pem, as a secret. Use a key pair of its own for each.");
        return 0;
    }

    /// <summary>Prints an access token for the admin key or the CI job's OIDC token (replaces <c>New-VersioneerToken.ps1</c>).</summary>
    /// <param name="context">The context.</param>
    /// <param name="server">The server options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> TokenAsync(CommandContext context, ServerOptions server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var session = Session.Create(context, server);
        if (session.Credentials.KeyId == null && session.Credentials.IdToken == null)
        {
            throw new FormatException($"vnr token needs the admin key (--key-id and --private-key, or {Credentials.KeyIdVariable} and {Credentials.PrivateKeyVariable}) or the CI job's OIDC token.");
        }

        var token = await session.RequireClient.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        context.Out.WriteLine(token);
        return 0;
    }

    /// <summary>Writes a file only its owner can read, from the start: a mode set afterwards leaves a moment to open it.</summary>
    private static void WritePrivate(string path, string text)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        File.Delete(path); // with --force: an existing file would keep its mode
        using var writer = new StreamWriter(path, new UTF8Encoding(false), options);
        writer.Write(text);
    }
}

/// <summary>The options of <c>vnr key generate</c>.</summary>
/// <param name="Out">The file name: the private key goes to <c>&lt;out&gt;.pem</c>, the public key to <c>&lt;out&gt;.pub</c>.</param>
/// <param name="Force">Whether to overwrite existing files.</param>
internal sealed record GenerateKeyOptions(string Out, bool Force = false);
