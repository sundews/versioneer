// --------------------------------------------------------------------------------------------------------------------
// <copyright file="AccountVerbs.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Cli.Verbs;

using Sundew.CommandLine;
using Versioneer.Client.Commands;

/// <summary><c>vnr account</c>: holds the sub-verbs.</summary>
internal sealed class AccountVerbs : IVerb
{
    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "account";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Creates and lists accounts (admin)";

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
    }
}

/// <summary><c>vnr account create</c>.</summary>
internal sealed class CreateAccountVerb : IVerb
{
    private readonly ServerArguments server = new();
    private string name = string.Empty;
    private string kind = "organization";

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "create";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Creates an account: names, claims, deploy keys and trust policies belong to one (admin)";

    /// <summary>Gets the server options.</summary>
    public ServerOptions Server => this.server.Options;

    /// <summary>Gets the account's name.</summary>
    public string AccountName => this.name;

    /// <summary>Gets the kind.</summary>
    public string Kind => this.kind;

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequiredValue("name", () => this.name, x => this.name = x, "The name: letters, digits and hyphens, e.g. sundews");
        argumentsBuilder.AddOptional("k", "kind", () => this.kind, x => this.kind = x, "organization or user", defaultValueText: "organization");
        this.server.Configure(argumentsBuilder);
    }
}

/// <summary><c>vnr account list</c>.</summary>
internal sealed class ListAccountsVerb : IVerb
{
    private readonly ServerArguments server = new();

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "list";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Lists the accounts (admin)";

    /// <summary>Gets the server options.</summary>
    public ServerOptions Server => this.server.Options;

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder) => this.server.Configure(argumentsBuilder);
}
