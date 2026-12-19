// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedVerbs.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Cli.Verbs;

using System.Collections.Generic;
using Sundew.CommandLine;
using Versioneer.Client.Commands;

/// <summary><c>vnr feeds</c>: holds the sub-verbs.</summary>
internal sealed class FeedVerbs : IVerb
{
    /// <summary>The help text of <c>--from</c>.</summary>
    internal const string FromHelp = "The feed: nuget-v3[:<service index URL>], npm[:<registry URL>] or cargo-sparse[:<index URL>] (no URL: nuget.org, npmjs, crates.io)";

    /// <summary>The help text of <c>--name</c>.</summary>
    internal const string NameHelp = "The package's name in the feed, e.g. @acme/my-tool for semver/my-tool";

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "feeds";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Lists, adds, removes and syncs the feeds a package's versions are expected on";

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
    }
}

/// <summary><c>vnr feeds list</c>.</summary>
internal sealed class FeedListVerb : IVerb
{
    private readonly ServerArguments server = new();
    private string? package;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "list";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Lists the package's expected feeds and their stages";

    /// <summary>Gets the server options.</summary>
    public ServerOptions Server => this.server.Options;

    /// <summary>Gets the package, or <c>null</c> for the one in <c>versioneer.yml</c>.</summary>
    public string? Package => this.package;

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddOptional("p", "package", () => this.package, x => this.package = x, "The package", defaultValueText: "package in versioneer.yml");
        this.server.Configure(argumentsBuilder);
    }
}

/// <summary><c>vnr feeds add</c>.</summary>
internal sealed class FeedAddVerb : IVerb
{
    private readonly ServerArguments server = new();
    private readonly List<string> stages = [];
    private string from = string.Empty;
    private string? package;
    private string? feedName;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "add";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Adds an expected feed, or replaces the stages of one the package has; creates the package if needed (admin)";

    /// <summary>Gets the options.</summary>
    public FeedOptions Options => new(this.server.Options, this.from, this.package, this.feedName, this.stages);

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequired("f", "from", () => this.from, x => this.from = x, FeedVerbs.FromHelp);
        argumentsBuilder.AddOptional("p", "package", () => this.package, x => this.package = x, "The package", defaultValueText: "package in versioneer.yml");
        argumentsBuilder.AddOptional(null, "name", () => this.feedName, x => this.feedName = x, FeedVerbs.NameHelp, defaultValueText: "the package's name");

        // Repeatable (--stage production --stage test): each occurrence adds one.
        argumentsBuilder.AddOptional("s", "stage", () => null, x => this.stages.Add(x), "A stage whose versions are expected on the feed; repeat it for more", defaultValueText: "every stage");
        this.server.Configure(argumentsBuilder);
    }
}

/// <summary><c>vnr feeds remove</c>.</summary>
internal sealed class FeedRemoveVerb : IVerb
{
    private readonly ServerArguments server = new();
    private string from = string.Empty;
    private string? package;
    private string? feedName;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "remove";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Removes an expected feed (admin)";

    /// <summary>Gets the options.</summary>
    public FeedOptions Options => new(this.server.Options, this.from, this.package, this.feedName);

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequired("f", "from", () => this.from, x => this.from = x, FeedVerbs.FromHelp);
        argumentsBuilder.AddOptional("p", "package", () => this.package, x => this.package = x, "The package", defaultValueText: "package in versioneer.yml");
        argumentsBuilder.AddOptional(null, "name", () => this.feedName, x => this.feedName = x, FeedVerbs.NameHelp, defaultValueText: "the package's name");
        this.server.Configure(argumentsBuilder);
    }
}

/// <summary><c>vnr feeds sync</c>.</summary>
internal sealed class FeedSyncVerb : IVerb
{
    private readonly ServerArguments server = new();
    private string? package;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "sync";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Has the server read every expected feed now and mark the versions on them seen (admin; exit code 1 when no feed can be read)";

    /// <summary>Gets the server options.</summary>
    public ServerOptions Server => this.server.Options;

    /// <summary>Gets the package, or <c>null</c> for the one in <c>versioneer.yml</c>.</summary>
    public string? Package => this.package;

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddOptional("p", "package", () => this.package, x => this.package = x, "The package", defaultValueText: "package in versioneer.yml");
        this.server.Configure(argumentsBuilder);
    }
}
