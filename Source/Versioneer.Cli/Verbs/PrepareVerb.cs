// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PrepareVerb.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Cli.Verbs;

using System.Collections.Generic;
using Sundew.CommandLine;
using Versioneer.Client.Commands;
using Versioneer.Client.Output;

/// <summary><c>vnr prepare</c> (ADR 0022).</summary>
internal sealed class PrepareVerb : IVerb
{
    private readonly ServerArguments server = new();
    private readonly List<string> outputFormats = [];
    private string stageFile = string.Empty;
    private string? package;
    private string? leaseTime;
    private string? commit;
    private string? tagPattern;
    private string? hotfix;
    private string? outputFile;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "prepare";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Before the version analysis of a stable build: takes the package's lease, waits until it holds it, finds the release base on HEAD's history and starts the lease keeper; a prerelease needs no lease (none)";

    /// <summary>Gets the options.</summary>
    public PrepareOptions Options => new(this.server.Options, this.stageFile, this.package, this.leaseTime, this.commit, this.tagPattern, this.outputFormats, this.outputFile, this.hotfix);

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequired("sf", "stage-file", () => this.stageFile, x => this.stageFile = x, "The stage file spt stage --stage-file wrote");
        argumentsBuilder.AddOptional("p", "package", () => this.package, x => this.package = x, "The package", defaultValueText: "package in versioneer.yml");
        argumentsBuilder.AddOptional(null, "lease-time", () => this.leaseTime, x => this.leaseTime = x, "How long to hold the lease once acquired, e.g. 15m, 900s or 1h; the server caps it", defaultValueText: "15m");
        argumentsBuilder.AddOptional(null, "commit", () => this.commit, x => this.commit = x, "The commit that is built: a full commit name or a revision", defaultValueText: "git's HEAD");
        argumentsBuilder.AddOptional(null, "tag-pattern", () => this.tagPattern, x => this.tagPattern = x, "The release tags when no version with a commit is on the history, a git glob; the version follows the text before the first wildcard", defaultValueText: ReleaseBase.DefaultTagPattern);
        argumentsBuilder.AddOptional(null, "hotfix", () => this.hotfix, x => this.hotfix = x, "Whether the build is a hotfix of the release base (patch step above 1): blank looks for releases on other histories on the stage's hotfix branches only (its pattern's Hotfix group), auto on any branch, true and false decide without looking; on a prerelease stage it looks without a lease", defaultValueText: "as the stage says");
        OutputArguments.Configure(argumentsBuilder, this.outputFormats, () => this.outputFile, x => this.outputFile = x, OutputFormats.PrepareNames, "prints the lease");
        this.server.Configure(argumentsBuilder);
    }
}
