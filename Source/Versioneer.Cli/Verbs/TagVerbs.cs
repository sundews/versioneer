// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TagVerbs.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Cli.Verbs;

using System.Collections.Generic;
using Sundew.CommandLine;
using Versioneer.Client.Commands;
using Versioneer.Client.Output;

/// <summary><c>vnr tag</c>: holds the sub-verbs for release tags and pending markers (ADR 0024).</summary>
internal sealed class TagVerbs : IVerb
{
    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "tag";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Fetches, lists, prunes, creates and checks release tags and pending markers; needs no server";

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
    }
}

/// <summary>The options every <c>vnr tag</c> verb has.</summary>
internal abstract class TagVerb : IVerb
{
    private string? remote;
    private string? tagPattern;
    private string? config;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public abstract string Name { get; }

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public abstract string HelpText { get; }

    /// <summary>Gets the server options, which only name the configuration.</summary>
    protected ServerOptions Server => new(ConfigPath: this.config);

    /// <summary>Gets the remote.</summary>
    protected string? Remote => this.remote;

    /// <summary>Gets the tag pattern.</summary>
    protected string? TagPattern => this.tagPattern;

    /// <inheritdoc/>
    public virtual void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddOptional(null, "remote", () => this.remote, x => this.remote = x, "The git remote of the release tags and pending markers", defaultValueText: "remote in versioneer.yml, else origin");
        argumentsBuilder.AddOptional(null, "tag-pattern", () => this.tagPattern, x => this.tagPattern = x, "The release tags and pending markers: a prefix followed by *, the version follows the prefix", defaultValueText: "tagPattern in versioneer.yml, else " + ReleaseBase.DefaultTagPattern);
        argumentsBuilder.AddOptional("c", "config", () => this.config, x => this.config = x, "The configuration file", defaultValueText: "versioneer.yml here or above, up to the git root");
    }
}

/// <summary><c>vnr tag fetch</c>.</summary>
internal sealed class TagFetchVerb : TagVerb
{
    /// <inheritdoc/>
    public override string Name => "fetch";

    /// <inheritdoc/>
    public override string HelpText => "Makes the local release tags and pending markers those of the remote, as vnr prepare does, and says what changed; a local tag matching the pattern that the remote doesn't have is deleted, other tags stay";

    /// <summary>Gets the options.</summary>
    public TagOptions Options => new(this.Server, this.Remote, this.TagPattern);
}

/// <summary><c>vnr tag list</c>.</summary>
internal sealed class TagListVerb : TagVerb
{
    private readonly List<string> outputFormats = [];
    private string? count;
    private bool offline;
    private string? outputFile;

    /// <inheritdoc/>
    public override string Name => "list";

    /// <inheritdoc/>
    public override string HelpText => "Lists the remote's release tags and all its pending markers, highest version first, with commit, age, run and whether HEAD's history has them; changes no local tag";

    /// <summary>Gets the options.</summary>
    public TagListOptions Options => new(this.Server, this.Remote, this.TagPattern, this.count, this.offline, this.outputFormats, this.outputFile);

    /// <inheritdoc/>
    public override void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddOptional("n", "count", () => this.count, x => this.count = x, "How many release tags are listed; 0 lists all", defaultValueText: "20");
        argumentsBuilder.AddSwitch(null, "offline", this.offline, x => this.offline = x, "Lists the clone's own release tags and markers instead of the remote's");
        base.Configure(argumentsBuilder);
        OutputArguments.Configure(argumentsBuilder, this.outputFormats, () => this.outputFile, x => this.outputFile = x, OutputFormats.TagListNames, "prints a table");
    }
}

/// <summary><c>vnr tag prune</c>.</summary>
internal sealed class TagPruneVerb : TagVerb
{
    private readonly List<string> packages = [];
    private string? feed;
    private string? version;
    private string? olderThan;
    private bool apply;

    /// <inheritdoc/>
    public override string Name => "prune";

    /// <inheritdoc/>
    public override string HelpText => "Settles pending markers no run will complete: published ones become release tags, unpublished ones and leftovers are deleted; a dry run without --apply";

    /// <summary>Gets the options.</summary>
    public TagPruneOptions Options => new(this.Server, this.Remote, this.TagPattern, this.feed, this.packages, this.version, this.olderThan, this.apply);

    /// <inheritdoc/>
    public override void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddOptional("f", "feed", () => this.feed, x => this.feed = x, "The NuGet v3 feed that tells whether a version was published, e.g. https://api.nuget.org/v3/index.json; read without credentials", defaultValueText: "none: only markers beside their release tag are settled");
        argumentsBuilder.AddOptionalList("p", "packages", this.packages, "Every package that is released together, e.g. nuget/Sundew.Base: a version is published when the feed has it of all of them", defaultValueText: "package in versioneer.yml");
        argumentsBuilder.AddOptional("v", "version", () => this.version, x => this.version = x, "Settles only this version's marker, and completes it whatever its age", defaultValueText: "every marker");
        argumentsBuilder.AddOptional(null, "older-than", () => this.olderThan, x => this.olderThan = x, "Keeps markers younger than this many days, whose run may still publish (a job can wait 30 days for an approval on GitHub); 0 also deletes the marker of --version at once", defaultValueText: "7");
        argumentsBuilder.AddSwitch(null, "apply", this.apply, x => this.apply = x, "Does it, instead of only saying what would be done");
        base.Configure(argumentsBuilder);
    }
}

/// <summary><c>vnr tag create</c>.</summary>
internal sealed class TagCreateVerb : TagVerb
{
    private string version = string.Empty;
    private string? commit;

    /// <inheritdoc/>
    public override string Name => "create";

    /// <inheritdoc/>
    public override string HelpText => "Creates the release tag of a version released outside a pipeline on the remote; never moves a tag or takes a reserved version";

    /// <summary>Gets the options.</summary>
    public TagCreateOptions Options => new(this.Server, this.version, this.commit, this.Remote, this.TagPattern);

    /// <inheritdoc/>
    public override void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequiredValue("version", () => this.version, x => this.version = x, "The version, e.g. 1.3.20");
        argumentsBuilder.AddOptional(null, "commit", () => this.commit, x => this.commit = x, "The commit that was released, also a branch or another tag", defaultValueText: "HEAD");
        base.Configure(argumentsBuilder);
    }
}

/// <summary><c>vnr tag check</c>.</summary>
internal sealed class TagCheckVerb : TagVerb
{
    private string? project;

    /// <inheritdoc/>
    public override string Name => "check";

    /// <inheritdoc/>
    public override string HelpText => "Finds release tags and pending markers that contradict each other or that vnr ignores; exit code 1 on an error, 0 with only warnings";

    /// <summary>Gets the options.</summary>
    public TagCheckOptions Options => new(this.Server, this.Remote, this.TagPattern, this.project);

    /// <inheritdoc/>
    public override void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddOptional(null, "project", () => this.project, x => this.project = x, "A restored project whose SppPatchStep, SppReleaseTagFormat and SppReleaseMarkerPrefix are compared with versioneer.yml; needs the .NET SDK", defaultValueText: "none");
        base.Configure(argumentsBuilder);
    }
}
