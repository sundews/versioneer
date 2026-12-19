// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ServerArguments.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Cli.Verbs;

using Sundew.CommandLine;
using Versioneer.Client.Commands;

/// <summary>The options every verb that talks to the server has.</summary>
internal sealed class ServerArguments
{
    private string? server;
    private string? config;
    private string? keyId;
    private string? privateKey;
    private double? timeout;

    /// <summary>Gets the options.</summary>
    public ServerOptions Options => new(this.server, this.config, this.keyId, this.privateKey, this.timeout);

    /// <summary>Adds the options.</summary>
    /// <param name="builder">The builder.</param>
    public void Configure(IArgumentsBuilder builder)
    {
        builder.AddOptional(null, "server", () => this.server, x => this.server = x, "The server's URL", defaultValueText: "VERSIONEER_SERVER, or server in versioneer.yml");
        builder.AddOptional("c", "config", () => this.config, x => this.config = x, "The configuration file", defaultValueText: "versioneer.yml here or above, up to the git root");
        builder.AddOptional(null, "key-id", () => this.keyId, x => this.keyId = x, "The deploy key ID (dk_…), or admin", defaultValueText: "VERSIONEER_KEY_ID");
        builder.AddOptional(null, "private-key", () => this.privateKey, x => this.privateKey = x, "The PEM file of the key's private key", defaultValueText: "VERSIONEER_PRIVATE_KEY (PEM text or a file)");
        builder.AddOptional(
            null,
            "timeout",
            ci => this.timeout?.ToString(ci),
            (x, ci) => this.timeout = double.Parse(x, ci),
            "The request timeout in seconds",
            defaultValueText: "10 in CI (with retries), else 5");
    }
}
