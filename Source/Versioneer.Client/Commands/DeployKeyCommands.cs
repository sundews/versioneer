// --------------------------------------------------------------------------------------------------------------------
// <copyright file="DeployKeyCommands.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.Api;
using Versioneer.Client.Auth;

/// <summary><c>vnr deploy-key</c> and <c>vnr token</c> (plan §7.2).</summary>
internal static class DeployKeyCommands
{
    /// <summary>Creates a key pair. The private key never leaves this machine; only the public key goes to the server.</summary>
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

        var (privateKey, publicKey) = DeployKeys.Generate();
        File.WriteAllText(privatePath, privateKey);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(privatePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.WriteAllText(publicPath, publicKey);
        context.Error.WriteLine($"Wrote the private key to {options.Out}.pem and the public key to {options.Out}.pub.");
        context.Error.WriteLine($"Add it with: vnr deploy-key add <pattern> --account <account> --name {Path.GetFileName(options.Out)} --public-key {options.Out}.pub");
        context.Error.WriteLine($"In CI, set {Credentials.KeyIdVariable} to its ID and {Credentials.PrivateKeyVariable} to the contents of {options.Out}.pem, both as secrets.");
        return 0;
    }

    /// <summary>Adds a deploy key and prints its ID. Needs an admin token.</summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="now">The current time, for relative expiry.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> AddAsync(CommandContext context, AddKeyOptions options, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        using var session = Session.Create(context, options.Server);
        var publicKey = File.ReadAllText(context.FullPath(options.PublicKey));
        var key = await session.RequireClient.AddDeployKeyAsync(
            options.Account,
            new CreateDeployKeyBody(
                options.Name,
                publicKey,
                options.Patterns,
                options.Allow is { Count: > 0 } allow ? [.. allow.SelectMany(x => x.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))] : ["stable", "prerelease"],
                ParseExpiry(options.Expires, now),
                options.AllowedNetworks is { Count: > 0 } networks ? networks : null,
                options.AllowProtected ? true : null),
            cancellationToken).ConfigureAwait(false);
        session.Log($"Added deploy key '{key.Name}' for {string.Join(", ", key.Patterns)} ({string.Join(", ", key.Allow)}), expires {key.ExpiresAt.ToUniversalTime():yyyy-MM-dd}.");
        context.Out.WriteLine(key.Id);
        return 0;
    }

    /// <summary>Lists an account's deploy keys.</summary>
    /// <param name="context">The context.</param>
    /// <param name="server">The server options.</param>
    /// <param name="account">The account.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> ListAsync(CommandContext context, ServerOptions server, string account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var session = Session.Create(context, server);
        var keys = await session.RequireClient.ListDeployKeysAsync(account, cancellationToken).ConfigureAwait(false);
        foreach (var key in keys)
        {
            var state = key.RevokedAt != null ? "revoked" : key.ExpiresAt < DateTime.UtcNow ? "expired" : $"expires {key.ExpiresAt.ToUniversalTime():yyyy-MM-dd}";
            context.Out.WriteLine($"{key.Id}  {key.Name}  {string.Join(" ", key.Patterns)}  {string.Join(",", key.Allow)}  {state}");
        }

        return 0;
    }

    /// <summary>Revokes a deploy key.</summary>
    /// <param name="context">The context.</param>
    /// <param name="server">The server options.</param>
    /// <param name="account">The account.</param>
    /// <param name="id">The key ID.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> RevokeAsync(CommandContext context, ServerOptions server, string account, string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var session = Session.Create(context, server);
        await session.RequireClient.RevokeDeployKeyAsync(account, id, cancellationToken).ConfigureAwait(false);
        session.Log($"Revoked {id}.");
        return 0;
    }

    /// <summary>Prints an access token for the key or the CI job's OIDC token (replaces <c>New-VersioneerToken.ps1</c>).</summary>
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
            throw new FormatException($"vnr token needs a key (--key-id and --private-key, or {Credentials.KeyIdVariable} and {Credentials.PrivateKeyVariable}) or the CI job's OIDC token.");
        }

        var token = await session.RequireClient.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        context.Out.WriteLine(token);
        return 0;
    }

    /// <summary>Parses an expiry: an ISO date or time, or a duration such as <c>1y</c>, <c>6m</c>, <c>90d</c>.</summary>
    /// <param name="value">The value.</param>
    /// <param name="now">The current time.</param>
    /// <returns>The expiry in UTC.</returns>
    /// <exception cref="FormatException">The value is invalid.</exception>
    public static DateTime ParseExpiry(string value, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(value);
        var trimmed = value.Trim();
        if (trimmed.Length > 1 && int.TryParse(trimmed.AsSpan(0, trimmed.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var amount))
        {
            switch (char.ToLowerInvariant(trimmed[^1]))
            {
                case 'y':
                    return now.UtcDateTime.AddYears(amount);
                case 'm':
                    return now.UtcDateTime.AddMonths(amount);
                case 'd':
                    return now.UtcDateTime.AddDays(amount);
            }
        }

        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
        {
            return date.UtcDateTime;
        }

        throw new FormatException($"'{value}' isn't an expiry. Use a date (2027-11-25) or a duration (1y, 6m, 90d).");
    }
}

/// <summary>The options of <c>vnr deploy-key generate</c>.</summary>
/// <param name="Out">The file name: the private key goes to <c>&lt;out&gt;.pem</c>, the public key to <c>&lt;out&gt;.pub</c>.</param>
/// <param name="Force">Whether to overwrite existing files.</param>
internal sealed record GenerateKeyOptions(string Out, bool Force = false);

/// <summary>The options of <c>vnr deploy-key add</c>.</summary>
/// <param name="Server">The server options.</param>
/// <param name="Account">The account.</param>
/// <param name="Patterns">The patterns, e.g. <c>nuget/Sundew*</c>.</param>
/// <param name="Name">The key's name.</param>
/// <param name="PublicKey">The public key file.</param>
/// <param name="Allow"><c>stable</c> and/or <c>prerelease</c>.</param>
/// <param name="Expires">When it expires: a date, or a duration such as <c>1y</c> or <c>90d</c>.</param>
/// <param name="AllowedNetworks">CIDR ranges.</param>
/// <param name="AllowProtected">Admin override for protected names.</param>
internal sealed record AddKeyOptions(
    ServerOptions Server,
    string Account,
    IReadOnlyList<string> Patterns,
    string Name,
    string PublicKey,
    IReadOnlyList<string>? Allow = null,
    string Expires = "1y",
    IReadOnlyList<string>? AllowedNetworks = null,
    bool AllowProtected = false);
