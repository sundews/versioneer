// --------------------------------------------------------------------------------------------------------------------
// <copyright file="DeployKeyVerbs.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Cli.Verbs;

using System.Collections.Generic;
using Sundew.CommandLine;
using Versioneer.Client.Commands;

/// <summary><c>vnr deploy-key</c>: holds the sub-verbs.</summary>
internal sealed class DeployKeyVerbs : IVerb
{
    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "deploy-key";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Creates, adds, lists and revokes deploy keys (ECDSA P-256)";

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
    }
}

/// <summary><c>vnr deploy-key generate</c>.</summary>
internal sealed class GenerateKeyVerb : IVerb
{
    private string output = string.Empty;
    private bool force;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "generate";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Creates a key pair: <out>.pem (private, keep it secret) and <out>.pub (public, for the server)";

    /// <summary>Gets the options.</summary>
    public GenerateKeyOptions Options => new(this.output, this.force);

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequired("o", "out", () => this.output, x => this.output = x, "The file name without extension, e.g. jenkins-release");
        argumentsBuilder.AddSwitch(null, "force", this.force, x => this.force = x, "Overwrites existing files");
    }
}

/// <summary><c>vnr deploy-key add</c>.</summary>
internal sealed class AddKeyVerb : IVerb
{
    private readonly ServerArguments server = new();
    private readonly List<string> patterns = [];
    private readonly List<string> allow = [];
    private readonly List<string> allowedNetworks = [];
    private string account = string.Empty;
    private string name = string.Empty;
    private string publicKey = string.Empty;
    private string expires = "1y";
    private bool allowProtected;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "add";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Adds a deploy key and claims its patterns for the account; prints the key ID (admin)";

    /// <summary>Gets the options.</summary>
    public AddKeyOptions Options => new(this.server.Options, this.account, this.patterns, this.name, this.publicKey, this.allow, this.expires, this.allowedNetworks, this.allowProtected);

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequiredValues("patterns", this.patterns, "The names or prefixes the key may version, e.g. nuget/Sundew*");
        argumentsBuilder.AddRequired("a", "account", () => this.account, x => this.account = x, "The account");
        argumentsBuilder.AddRequired("n", "name", () => this.name, x => this.name = x, "The key's name, e.g. the pipeline");
        argumentsBuilder.AddRequired("k", "public-key", () => this.publicKey, x => this.publicKey = x, "The public key file: PEM (from generate or openssl) or an OpenSSH ecdsa-sha2-nistp256 line");
        argumentsBuilder.AddOptionalList(null, "allow", this.allow, "stable and/or prerelease", defaultValueText: "both");
        argumentsBuilder.AddOptional("e", "expires", () => this.expires, x => this.expires = x, "A date (2027-11-25) or a duration (1y, 6m, 90d); at most 2 years", defaultValueText: "1y");
        argumentsBuilder.AddOptionalList(null, "allowed-networks", this.allowedNetworks, "CIDR ranges the key may be used from, e.g. 10.20.0.0/16");
        argumentsBuilder.AddSwitch(null, "allow-protected", this.allowProtected, x => this.allowProtected = x, "Admin override for a protected name (plan §6.3)");
        this.server.Configure(argumentsBuilder);
    }
}

/// <summary><c>vnr deploy-key list</c>.</summary>
internal sealed class ListKeysVerb : IVerb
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
    public string HelpText => "Lists an account's deploy keys";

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

/// <summary><c>vnr deploy-key revoke</c>.</summary>
internal sealed class RevokeKeyVerb : IVerb
{
    private readonly ServerArguments server = new();
    private string id = string.Empty;
    private string account = string.Empty;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "revoke";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Revokes a deploy key (admin)";

    /// <summary>Gets the server options.</summary>
    public ServerOptions Server => this.server.Options;

    /// <summary>Gets the key ID.</summary>
    public string Id => this.id;

    /// <summary>Gets the account.</summary>
    public string Account => this.account;

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequiredValue("id", () => this.id, x => this.id = x, "The key ID (dk_…)");
        argumentsBuilder.AddRequired("a", "account", () => this.account, x => this.account = x, "The account");
        this.server.Configure(argumentsBuilder);
    }
}

/// <summary><c>vnr token</c>.</summary>
internal sealed class TokenVerb : IVerb
{
    private readonly ServerArguments server = new();

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "token";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Prints an access token for a deploy key or the admin key, e.g. for calling the API directly";

    /// <summary>Gets the server options.</summary>
    public ServerOptions Server => this.server.Options;

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder) => this.server.Configure(argumentsBuilder);
}
