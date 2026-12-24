// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ConcludeVerb.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Cli.Verbs;

using System.Collections.Generic;
using Sundew.CommandLine;
using Versioneer.Client.Commands;

/// <summary><c>vnr conclude</c> (ADR 0022).</summary>
internal sealed class ConcludeVerb : IVerb
{
    private readonly ServerArguments server = new(withKey: false);
    private readonly List<string> write = [];
    private readonly List<string> outputFormats = [];
    private string lease = string.Empty;
    private string? stageFile;
    private string? stage;
    private string? gitRef;
    private string? prereleaseFormat;
    private string? prefix;
    private string? postfix;
    private string? jobStatus;
    private string? package;
    private string? scheme;
    private string? baseVersion;
    private string? bump;
    private string? bumpInput;
    private string? metadata;
    private string? metadataFormat;
    private string? parameter;
    private string? forceVersion;
    private string? commit;
    private string? hotfix;
    private string? tagPattern;
    private string? outputFile;
    private string? analysis;
    private string? remote;
    private string? run;
    private string? runAttempt;
    private bool offline;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "conclude";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "After the version analysis: numbers the version from the release tags and pending markers, the bump applied to the release base, reserves a stable version as a pending marker under vnr prepare's lease and releases the lease, or only releases the lease when the job failed; a prerelease (lease none) is numbered locally";

    /// <summary>Gets the options.</summary>
    public ConcludeOptions Options => new(
        this.server.Options,
        this.lease,
        this.jobStatus,
        this.stageFile,
        this.stage,
        this.gitRef,
        this.package,
        this.scheme,
        this.baseVersion,
        this.bump,
        this.bumpInput,
        this.prereleaseFormat,
        this.prefix,
        this.postfix,
        this.metadata,
        this.metadataFormat,
        this.parameter,
        this.write,
        this.outputFormats,
        this.outputFile,
        this.forceVersion,
        this.commit,
        this.hotfix,
        this.tagPattern,
        this.analysis,
        this.remote,
        this.run,
        this.runAttempt,
        this.offline);

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequired("l", "lease", () => this.lease, x => this.lease = x, "The lease vnr prepare wrote ({Lease}), or none for a prerelease");
        argumentsBuilder.AddOptional("js", "job-status", () => this.jobStatus, x => this.jobStatus = x, "The job's status so far, e.g. ${{ job.status }}: success, failure or cancelled (also Azure's Succeeded, SucceededWithIssues, Failed, Canceled); only success reserves a version", defaultValueText: "success");
        argumentsBuilder.AddOptional("sf", "stage-file", () => this.stageFile, x => this.stageFile = x, "Takes the stage from the file spt stage --stage-file wrote, as vnr prepare got it, instead of matching the ref; not with --stage or --ref", defaultValueText: "matches the ref");
        argumentsBuilder.AddOptional("r", "ref", () => this.gitRef, x => this.gitRef = x, "The git ref the stages in versioneer.yml are matched against; blank is none", defaultValueText: "from the CI system, else git");
        argumentsBuilder.AddOptional("s", "stage", () => this.stage, x => this.stage = x, "Uses this stage instead of matching the ref: a stage in versioneer.yml, the built-in none, or a stage of its own (stable unless --prerelease-format is given); blank is none");
        argumentsBuilder.AddOptional("p", "package", () => this.package, x => this.package = x, "The package", defaultValueText: "package in versioneer.yml");
        argumentsBuilder.AddOptional(null, "scheme", () => this.scheme, x => this.scheme = x, "three-part, four-part or calendar:<pattern>", defaultValueText: "scheme in versioneer.yml, else three-part");
        argumentsBuilder.AddOptional("b", "base", () => this.baseVersion, x => this.baseVersion = x, "The base version before the first release, e.g. 1.0", defaultValueText: "base in versioneer.yml");
        argumentsBuilder.AddOptional(null, "bump", () => this.bump, x => this.bump = x, "The version analysis' bump, applied to the release base: none, patch, minor or major; blank is none; alternative to --analysis", defaultValueText: "from bump in versioneer.yml");
        argumentsBuilder.AddOptional("a", "analysis", () => this.analysis, x => this.analysis = x, "The sva result file the bump comes from; a missing file is no bump");
        argumentsBuilder.AddOptional("bi", "bump-input", () => this.bumpInput, x => this.bumpInput = x, "The text the bump regexes match; <file reads a file", defaultValueText: "the commit message");
        argumentsBuilder.AddOptional("fv", "force-version", () => this.forceVersion, x => this.forceVersion = x, "On a stable stage, reserves this version instead of numbering one, and fails if it is taken; blank is none (e.g. SPP_FORCE_VERSION_IF_SET)");
        argumentsBuilder.AddOptional(null, "commit", () => this.commit, x => this.commit = x, "The commit the version is built from: a full commit name or a revision", defaultValueText: "git's HEAD, else the CI's commit");
        argumentsBuilder.AddOptional(null, "hotfix", () => this.hotfix, x => this.hotfix = x, "Whether the build is a hotfix of its release base, its next patch (patch step above 1): blank looks on the stage's hotfix branches only (its pattern's Hotfix group), auto on any branch, true and false decide without looking; also for a stable stage: pass vnr prepare's {Hotfix}", defaultValueText: "as the stage says");
        argumentsBuilder.AddOptional(null, "tag-pattern", () => this.tagPattern, x => this.tagPattern = x, "The release tags and pending markers: a prefix followed by *, the version follows the prefix", defaultValueText: "tagPattern in versioneer.yml, else " + ReleaseBase.DefaultTagPattern);
        argumentsBuilder.AddOptional(null, "remote", () => this.remote, x => this.remote = x, "The git remote of the release tags and pending markers", defaultValueText: "remote in versioneer.yml, else origin");
        argumentsBuilder.AddOptional(null, "run", () => this.run, x => this.run = x, "The run, <host>/<repository>/<run id>, written on the marker so a re-run reuses its version", defaultValueText: "the CI system's");
        argumentsBuilder.AddOptional(null, "run-attempt", () => this.runAttempt, x => this.runAttempt = x, "The run's attempt, a positive number", defaultValueText: "the CI system's");
        argumentsBuilder.AddSwitch(null, "offline", this.offline, x => this.offline = x, "For a prerelease: read the local release tags and markers only, without ls-remote");
        argumentsBuilder.AddOptional(null, "prerelease-format", () => this.prereleaseFormat, x => this.prereleaseFormat = x, "The prerelease format, e.g. u{DateTime}-{Stage}; makes the build a prerelease", defaultValueText: "the stage's");
        argumentsBuilder.AddOptional("pp", "prerelease-prefix", () => this.prefix, x => this.prefix = x, "The prerelease prefix", defaultValueText: "the stage's");
        argumentsBuilder.AddOptional("ps", "prerelease-postfix", () => this.postfix, x => this.postfix = x, "The prerelease postfix", defaultValueText: "the stage's");
        argumentsBuilder.AddOptional("m", "metadata", () => this.metadata, x => this.metadata = x, "The build metadata");
        argumentsBuilder.AddOptional(null, "metadata-format", () => this.metadataFormat, x => this.metadataFormat = x, "The metadata format");
        argumentsBuilder.AddOptional(null, "parameter", () => this.parameter, x => this.parameter = x, "The value of {Parameter}");
        argumentsBuilder.AddOptionalList("w", "write", this.write, "Manifests to write the version into: Directory.Build.props, *.csproj, Cargo.toml, package.json", defaultValueText: "write in versioneer.yml");
        OutputArguments.Configure(argumentsBuilder, this.outputFormats, () => this.outputFile, x => this.outputFile = x);
        this.server.Configure(argumentsBuilder);
    }
}
