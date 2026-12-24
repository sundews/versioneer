// --------------------------------------------------------------------------------------------------------------------
// <copyright file="CompleteVerb.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Cli.Verbs;

using System.Collections.Generic;
using Sundew.CommandLine;
using Versioneer.Client.Commands;
using Versioneer.Client.Output;

/// <summary><c>vnr complete</c> (ADR 0024).</summary>
internal sealed class CompleteVerb : IVerb
{
    private readonly List<string> outputFormats = [];
    private string? version;
    private string? marker;
    private string? publishOutcome;
    private string? remote;
    private string? tagPattern;
    private string? run;
    private string? runAttempt;
    private string? config;
    private string? outputFile;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "complete";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "After the publish: turns the pending marker vnr conclude reserved into the release tag (success), deletes this run attempt's own marker (skipped) or keeps it (failure, cancelled, unknown) so a re-run reuses the version; needs no server, and a blank or prerelease version does nothing";

    /// <summary>Gets the options.</summary>
    public CompleteOptions Options => new(
        new ServerOptions(ConfigPath: this.config),
        this.version,
        this.marker,
        this.publishOutcome,
        this.remote,
        this.tagPattern,
        this.run,
        this.runAttempt,
        this.outputFormats,
        this.outputFile);

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddOptional("v", "version", () => this.version, x => this.version = x, "The version vnr conclude gave ({Version}); metadata is ignored, and blank or a prerelease does nothing", defaultValueText: "none: nothing to complete");
        argumentsBuilder.AddOptional("po", "publish-outcome", () => this.publishOutcome, x => this.publishOutcome = x, "How the publish ended: success creates the release tag, skipped deletes this run attempt's own marker, failure and cancelled keep it (also Azure's Succeeded, SucceededWithIssues, Failed, Canceled)", defaultValueText: "unknown: the marker is kept");
        argumentsBuilder.AddOptional(null, "marker", () => this.marker, x => this.marker = x, "The marker's object ID vnr conclude gave ({MarkerId}): success completes and skipped deletes the marker only if it is this object");
        argumentsBuilder.AddOptional(null, "remote", () => this.remote, x => this.remote = x, "The git remote of the release tags and pending markers", defaultValueText: "remote in versioneer.yml, else origin");
        argumentsBuilder.AddOptional(null, "tag-pattern", () => this.tagPattern, x => this.tagPattern = x, "The release tags and pending markers: a prefix followed by *, the version follows the prefix", defaultValueText: "tagPattern in versioneer.yml, else " + ReleaseBase.DefaultTagPattern);
        argumentsBuilder.AddOptional(null, "run", () => this.run, x => this.run = x, "The run, <host>/<repository>/<run id>, compared with the marker's and the tag's", defaultValueText: "the CI system's");
        argumentsBuilder.AddOptional(null, "run-attempt", () => this.runAttempt, x => this.runAttempt = x, "The run's attempt, a positive number", defaultValueText: "the CI system's");
        argumentsBuilder.AddOptional("c", "config", () => this.config, x => this.config = x, "The configuration file", defaultValueText: "versioneer.yml here or above, up to the git root");
        OutputArguments.Configure(argumentsBuilder, this.outputFormats, () => this.outputFile, x => this.outputFile = x, OutputFormats.CompleteNames, "prints nothing");
    }
}
