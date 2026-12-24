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
    private readonly ServerArguments server = new(withKey: false);
    private readonly List<string> outputFormats = [];
    private string? stageFile;
    private string? stage;
    private string? gitRef;
    private string? package;
    private string? leaseTime;
    private string? commit;
    private string? tagPattern;
    private string? hotfix;
    private string? outputFile;
    private string? remote;
    private string? run;
    private string? runAttempt;
    private bool offline;
    private string? forceVersion;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "prepare";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Before the version analysis of a stable build: takes the package's lease, waits until it holds it, fetches release tags and pending markers, finds the release base on HEAD's history (the highest of them) and starts the lease keeper; a prerelease needs no lease (none)";

    /// <summary>Gets the options.</summary>
    public PrepareOptions Options => new(this.server.Options, this.stageFile, this.package, this.leaseTime, this.commit, this.tagPattern, this.outputFormats, this.outputFile, this.hotfix, this.remote, this.run, this.runAttempt, this.offline, this.forceVersion, this.stage, this.gitRef);

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddOptional("sf", "stage-file", () => this.stageFile, x => this.stageFile = x, "Takes the stage from the file spt stage --stage-file wrote instead of matching the ref; not with --stage or --ref", defaultValueText: "matches the ref");
        argumentsBuilder.AddOptional("r", "ref", () => this.gitRef, x => this.gitRef = x, "The git ref the stages in versioneer.yml are matched against; blank is none", defaultValueText: "from the CI system, else git");
        argumentsBuilder.AddOptional("s", "stage", () => this.stage, x => this.stage = x, "Uses this stage instead of matching the ref: a stage in versioneer.yml, the built-in none, or a stable stage of its own; blank is none");
        argumentsBuilder.AddOptional("p", "package", () => this.package, x => this.package = x, "The package", defaultValueText: "package in versioneer.yml");
        argumentsBuilder.AddOptional(null, "lease-time", () => this.leaseTime, x => this.leaseTime = x, "How long to hold the lease once acquired, e.g. 15m, 900s or 1h; the server caps it", defaultValueText: "15m");
        argumentsBuilder.AddOptional(null, "commit", () => this.commit, x => this.commit = x, "The commit that is built: a full commit name or a revision", defaultValueText: "git's HEAD");
        argumentsBuilder.AddOptional(null, "tag-pattern", () => this.tagPattern, x => this.tagPattern = x, "The release tags and pending markers: a prefix followed by *, the version follows the prefix", defaultValueText: "tagPattern in versioneer.yml, else " + ReleaseBase.DefaultTagPattern);
        argumentsBuilder.AddOptional(null, "hotfix", () => this.hotfix, x => this.hotfix = x, "Whether the build is a hotfix of the release base (patch step above 1): blank looks for releases on other histories on the stage's hotfix branches only (its pattern's Hotfix group), auto on any branch, true and false decide without looking; on a prerelease stage it looks without a lease", defaultValueText: "as the stage says");
        argumentsBuilder.AddOptional(null, "remote", () => this.remote, x => this.remote = x, "The git remote of the release tags and pending markers", defaultValueText: "remote in versioneer.yml, else origin");
        argumentsBuilder.AddOptional(null, "run", () => this.run, x => this.run = x, "The run, <host>/<repository>/<run id>, whose re-runs reuse its version", defaultValueText: "the CI system's");
        argumentsBuilder.AddOptional(null, "run-attempt", () => this.runAttempt, x => this.runAttempt = x, "The run's attempt, a positive number", defaultValueText: "the CI system's");
        argumentsBuilder.AddSwitch(null, "offline", this.offline, x => this.offline = x, "For a prerelease: read the local release tags and markers only, without ls-remote");
        argumentsBuilder.AddOptional("fv", "force-version", () => this.forceVersion, x => this.forceVersion = x, "The forced version vnr conclude gets: a commit released already isn't refused; blank is none (e.g. SPP_FORCE_VERSION_IF_SET)");
        OutputArguments.Configure(argumentsBuilder, this.outputFormats, () => this.outputFile, x => this.outputFile = x, OutputFormats.PrepareNames, "prints the lease");
        this.server.Configure(argumentsBuilder);
    }
}
