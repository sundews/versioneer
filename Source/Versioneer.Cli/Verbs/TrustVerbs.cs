// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TrustVerbs.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Cli.Verbs;

using Sundew.CommandLine;
using Versioneer.Client.Commands;

/// <summary><c>vnr trust</c>: holds the sub-verbs.</summary>
internal sealed class TrustVerbs : IVerb
{
    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "trust";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Applies, lists and removes trust policies for OIDC trusted publishing";

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
    }
}

/// <summary><c>vnr trust apply</c>.</summary>
internal sealed class TrustApplyVerb : IVerb
{
    private readonly ServerArguments server = new();
    private string file = string.Empty;
    private string? account;
    private bool noResolve;
    private bool allowProtected;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "apply";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Sets the trust policies of a package or prefix from a file, replacing its others, and claims it (admin)";

    /// <summary>Gets the options.</summary>
    public TrustApplyOptions Options => new(this.server.Options, this.file, this.account, this.noResolve, this.allowProtected);

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequired("f", "file", () => this.file, x => this.file = x, "The trust policy file (YAML)");
        argumentsBuilder.AddOptional("a", "account", () => this.account, x => this.account = x, "The account", defaultValueText: "account in the file");
        argumentsBuilder.AddSwitch(null, "no-resolve", this.noResolve, x => this.noResolve = x, "Doesn't look up GitHub IDs; they are pinned when the first token is exchanged");
        argumentsBuilder.AddSwitch(null, "allow-protected", this.allowProtected, x => this.allowProtected = x, "Admin override for a protected name (plan §6.3)");
        this.server.Configure(argumentsBuilder);
    }
}

/// <summary><c>vnr trust list</c>.</summary>
internal sealed class TrustListVerb : IVerb
{
    private readonly ServerArguments server = new();
    private string account = string.Empty;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "list";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Lists an account's trust policies and their pinned IDs";

    /// <summary>Gets the server options.</summary>
    public ServerOptions Server => this.server.Options;

    /// <summary>Gets the account.</summary>
    public string Account => this.account;

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequired("a", "account", () => this.account, x => this.account = x, "The account");
        this.server.Configure(argumentsBuilder);
    }
}

/// <summary><c>vnr trust remove</c>.</summary>
internal sealed class TrustRemoveVerb : IVerb
{
    private readonly ServerArguments server = new();
    private string name = string.Empty;
    private string account = string.Empty;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "remove";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Removes a trust policy (admin)";

    /// <summary>Gets the server options.</summary>
    public ServerOptions Server => this.server.Options;

    /// <summary>Gets the policy's name.</summary>
    public string PolicyName => this.name;

    /// <summary>Gets the account.</summary>
    public string Account => this.account;

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequiredValue("name", () => this.name, x => this.name = x, "The policy's name");
        argumentsBuilder.AddRequired("a", "account", () => this.account, x => this.account = x, "The account");
        this.server.Configure(argumentsBuilder);
    }
}
