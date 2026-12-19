// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AccountCommands.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.Api;

/// <summary>
/// <c>vnr account</c>: creates and lists accounts with the bootstrap admin key (ADR 0012), until people can sign in
/// (Phase 7) and accounts come from sign-in.
/// </summary>
internal static class AccountCommands
{
    /// <summary>Creates an account and prints its name.</summary>
    /// <param name="context">The context.</param>
    /// <param name="server">The server options.</param>
    /// <param name="name">The account's name.</param>
    /// <param name="kind"><c>organization</c> or <c>user</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> CreateAsync(CommandContext context, ServerOptions server, string name, string kind, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var session = Session.Create(context, server);
        var account = await session.RequireClient.CreateAccountAsync(new CreateAccountBody(name, kind), cancellationToken).ConfigureAwait(false);
        session.Log($"Created the {account.Kind} account '{account.Name}'.");
        context.Out.WriteLine(account.Name);
        return 0;
    }

    /// <summary>Lists the accounts.</summary>
    /// <param name="context">The context.</param>
    /// <param name="server">The server options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> ListAsync(CommandContext context, ServerOptions server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var session = Session.Create(context, server);
        foreach (var account in await session.RequireClient.ListAccountsAsync(cancellationToken).ConfigureAwait(false))
        {
            context.Out.WriteLine($"{account.Name}  {account.Kind}  created {account.CreatedAt.ToUniversalTime():yyyy-MM-dd}");
        }

        return 0;
    }
}
