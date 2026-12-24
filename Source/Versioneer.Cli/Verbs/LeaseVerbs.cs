// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LeaseVerbs.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Cli.Verbs;

using Sundew.CommandLine;
using Versioneer.Client.Commands;

/// <summary><c>vnr lease</c>: the lease keeper's verbs (ADR 0022); <c>vnr prepare</c> runs them, not people.</summary>
internal sealed class LeaseVerbs : IVerb
{
    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "lease";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Internal: the lease keeper vnr prepare starts";

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
    }
}

/// <summary><c>vnr lease keep</c> (ADR 0022).</summary>
internal sealed class LeaseKeepVerb : IVerb
{
    private readonly ServerArguments server = new(withKey: false);
    private string package = string.Empty;
    private string lease = string.Empty;
    private string until = string.Empty;
    private string? log;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "keep";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Internal: renews a held lease every 15 s until it ends or its hold time passes";

    /// <summary>Gets the options.</summary>
    public KeepOptions Options => new(this.server.Options, this.package, this.lease, this.until, this.log);

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequiredValue("package", () => this.package, x => this.package = x, "The package");
        argumentsBuilder.AddRequiredValue("lease", () => this.lease, x => this.lease = x, "The lease's ID");
        argumentsBuilder.AddRequired(null, "until", () => this.until, x => this.until = x, "When to stop at the latest, the lease's hold time (UTC)");
        argumentsBuilder.AddOptional(null, "log", () => this.log, x => this.log = x, "The log file", defaultValueText: "standard error");
        this.server.Configure(argumentsBuilder);
    }
}
