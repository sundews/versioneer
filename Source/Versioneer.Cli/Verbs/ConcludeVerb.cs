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
    private readonly ServerArguments server = new();
    private readonly List<string> write = [];
    private readonly List<string> outputFormats = [];
    private string stageFile = string.Empty;
    private string lease = string.Empty;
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

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "conclude";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "After the version analysis: allocates the version with vnr prepare's lease, the bump applied to the release base, or only releases the lease when the job failed; a prerelease (lease none) is allocated as vnr next does";

    /// <summary>Gets the options.</summary>
    public ConcludeOptions Options => new(
        new NextOptions(
            this.server.Options,
            this.package,
            this.scheme,
            this.baseVersion,
            this.bump,
            this.bumpInput,
            Metadata: this.metadata,
            MetadataFormat: this.metadataFormat,
            Parameter: this.parameter,
            Write: this.write,
            OutputFormats: this.outputFormats,
            OutputFile: this.outputFile,
            StageFile: this.stageFile,
            ForceVersion: this.forceVersion,
            Commit: this.commit,
            Hotfix: this.hotfix,
            TagPattern: this.tagPattern),
        this.lease,
        this.jobStatus);

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequired("sf", "stage-file", () => this.stageFile, x => this.stageFile = x, "The stage file spt stage --stage-file wrote, as vnr prepare got it");
        argumentsBuilder.AddRequired("l", "lease", () => this.lease, x => this.lease = x, "The lease vnr prepare wrote ({Lease}), or none for a prerelease");
        argumentsBuilder.AddOptional("js", "job-status", () => this.jobStatus, x => this.jobStatus = x, "The job's status so far, e.g. ${{ job.status }}: success, failure or cancelled (also Azure's Succeeded, SucceededWithIssues, Failed, Canceled); only success allocates", defaultValueText: "success");
        argumentsBuilder.AddOptional("p", "package", () => this.package, x => this.package = x, "The package", defaultValueText: "package in versioneer.yml");
        argumentsBuilder.AddOptional(null, "scheme", () => this.scheme, x => this.scheme = x, "three-part, four-part or calendar:<pattern>; sets a new package's scheme, otherwise a check", defaultValueText: "scheme in versioneer.yml; three-part for a new package");
        argumentsBuilder.AddOptional("b", "base", () => this.baseVersion, x => this.baseVersion = x, "The base version before the first release, e.g. 1.0", defaultValueText: "base in versioneer.yml");
        argumentsBuilder.AddOptional(null, "bump", () => this.bump, x => this.bump = x, "The version analysis' bump, applied to the release base: none, patch, minor or major; blank is none", defaultValueText: "from bump in versioneer.yml");
        argumentsBuilder.AddOptional("bi", "bump-input", () => this.bumpInput, x => this.bumpInput = x, "The text the bump regexes match; <file reads a file", defaultValueText: "the commit message");
        argumentsBuilder.AddOptional("fv", "force-version", () => this.forceVersion, x => this.forceVersion = x, "On a stable stage, records this version with the lease instead of allocating one, and fails if it is taken; blank is none (e.g. SPP_FORCE_VERSION_IF_SET)");
        argumentsBuilder.AddOptional(null, "commit", () => this.commit, x => this.commit = x, "The commit the version is built from: a full commit name or a revision", defaultValueText: "git's HEAD, else the CI's commit");
        argumentsBuilder.AddOptional(null, "hotfix", () => this.hotfix, x => this.hotfix = x, "For a prerelease, whether the build is a hotfix of its release base, previewing its next patch (patch step above 1): blank looks on the stage's hotfix branches only (its pattern's Hotfix group), auto on any branch, true and false decide without looking; a stable build's hotfix is on vnr prepare's lease", defaultValueText: "as the stage says");
        argumentsBuilder.AddOptional(null, "tag-pattern", () => this.tagPattern, x => this.tagPattern = x, "The release tags when no version with a commit is on the history, for the hotfix of a prerelease; a git glob, the version follows the text before the first wildcard", defaultValueText: ReleaseBase.DefaultTagPattern);
        argumentsBuilder.AddOptional("m", "metadata", () => this.metadata, x => this.metadata = x, "The build metadata");
        argumentsBuilder.AddOptional(null, "metadata-format", () => this.metadataFormat, x => this.metadataFormat = x, "The metadata format");
        argumentsBuilder.AddOptional(null, "parameter", () => this.parameter, x => this.parameter = x, "The value of {Parameter}");
        argumentsBuilder.AddOptionalList("w", "write", this.write, "Manifests to write the version into: Directory.Build.props, *.csproj, Cargo.toml, package.json", defaultValueText: "write in versioneer.yml");
        OutputArguments.Configure(argumentsBuilder, this.outputFormats, () => this.outputFile, x => this.outputFile = x);
        this.server.Configure(argumentsBuilder);
    }
}
