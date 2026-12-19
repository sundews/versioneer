// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedCredentialVerbs.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Cli.Verbs;

using Sundew.CommandLine;
using Versioneer.Client.Commands;

/// <summary><c>vnr feed-credentials</c>: holds the sub-verbs.</summary>
internal sealed class FeedCredentialVerbs : IVerb
{
    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "feed-credentials";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Lists, sets and removes the credentials a self-hosted server reads internal feeds with (admin)";

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
    }
}

/// <summary><c>vnr feed-credentials list</c>.</summary>
internal sealed class FeedCredentialListVerb : IVerb
{
    private readonly ServerArguments server = new();

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "list";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Lists the feed credentials: ID, prefix, scheme, user name and when last used; never the secrets (admin)";

    /// <summary>Gets the server options.</summary>
    public ServerOptions Server => this.server.Options;

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder) => this.server.Configure(argumentsBuilder);
}

/// <summary><c>vnr feed-credentials set</c>. The secret is never a command-line option.</summary>
internal sealed class FeedCredentialSetVerb : IVerb
{
    private readonly ServerArguments server = new();
    private string prefix = string.Empty;
    private string scheme = string.Empty;
    private string? username;
    private string? secretFile;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "set";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => $"Adds or replaces the credential for a URL prefix; the secret comes from {FeedCredentialCommands.SecretVariable} or --secret-file (admin)";

    /// <summary>Gets the options.</summary>
    public FeedCredentialOptions Options => new(this.server.Options, this.prefix, this.scheme, this.username, this.secretFile);

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequired(null, "prefix", () => this.prefix, x => this.prefix = x, "The URL prefix the credential covers, e.g. https://pkgs.dev.azure.com/acme/ (it must be on the server's allow-list)");
        argumentsBuilder.AddRequired(null, "scheme", () => this.scheme, x => this.scheme = x, "basic (NuGet feeds: user name and password or token), bearer (npm registries) or token (Cargo registries)");
        argumentsBuilder.AddOptional(null, "username", () => this.username, x => this.username = x, "The user name, for basic only", defaultValueText: "none");
        argumentsBuilder.AddOptional(null, "secret-file", () => this.secretFile, x => this.secretFile = x, "A file holding the password or token (trimmed)", defaultValueText: FeedCredentialCommands.SecretVariable);
        this.server.Configure(argumentsBuilder);
    }
}

/// <summary><c>vnr feed-credentials remove</c>.</summary>
internal sealed class FeedCredentialRemoveVerb : IVerb
{
    private readonly ServerArguments server = new();
    private string id = string.Empty;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "remove";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Removes a feed credential (admin)";

    /// <summary>Gets the server options.</summary>
    public ServerOptions Server => this.server.Options;

    /// <summary>Gets the credential's ID.</summary>
    public string Id => this.id;

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequiredValue("id", () => this.id, x => this.id = x, "The credential's ID, as vnr feed-credentials list shows it");
        this.server.Configure(argumentsBuilder);
    }
}
