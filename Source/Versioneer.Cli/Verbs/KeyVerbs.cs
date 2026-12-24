// --------------------------------------------------------------------------------------------------------------------
// <copyright file="KeyVerbs.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Cli.Verbs;

using Sundew.CommandLine;
using Versioneer.Client.Commands;

/// <summary><c>vnr key</c>: holds the sub-verbs.</summary>
internal sealed class KeyVerbs : IVerb
{
    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "key";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Creates key pairs (ECDSA P-256) for the server and its admin";

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
    }
}

/// <summary><c>vnr key generate</c>.</summary>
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
    public string HelpText => "Creates a key pair: <out>.pem (private, keep it secret) and <out>.pub (public)";

    /// <summary>Gets the options.</summary>
    public GenerateKeyOptions Options => new(this.output, this.force);

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequired("o", "out", () => this.output, x => this.output = x, "The file name without extension, e.g. versioneer-admin");
        argumentsBuilder.AddSwitch(null, "force", this.force, x => this.force = x, "Overwrites existing files");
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
    public string HelpText => "Prints an access token for the admin key or the CI job's OIDC token, e.g. for calling the API directly";

    /// <summary>Gets the server options.</summary>
    public ServerOptions Server => this.server.Options;

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder) => this.server.Configure(argumentsBuilder);
}
