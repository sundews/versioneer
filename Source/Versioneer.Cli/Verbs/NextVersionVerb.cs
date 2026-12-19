// --------------------------------------------------------------------------------------------------------------------
// <copyright file="NextVersionVerb.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Cli.Verbs;

using System.Collections.Generic;
using Sundew.CommandLine;
using Versioneer.Client.Commands;

/// <summary><c>vnr next</c>.</summary>
internal sealed class NextVersionVerb : IVerb
{
    private readonly ServerArguments server = new();
    private readonly List<string> write = [];
    private readonly List<string> outputFormats = [];
    private string? package;
    private string? scheme;
    private string? baseVersion;
    private string? bump;
    private string? bumpInput;
    private string? gitRef;
    private string? stage;
    private string? prereleaseFormat;
    private string? prefix;
    private string? postfix;
    private string? metadata;
    private string? metadataFormat;
    private string? parameter;
    private string? outputFile;
    private string? stageFile;
    private string? forceVersion;
    private string? commit;
    private string? hotfix;
    private string? tagPattern;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "next";

    /// <inheritdoc/>
    public string? ShortName => "n";

    /// <inheritdoc/>
    public string HelpText => "Gets the next version: matches the stage (or reads it from spt stage's stage file), takes a bump from the run, and writes the version to manifests and outputs";

    /// <summary>Gets the options.</summary>
    public NextOptions Options => new(
        this.server.Options,
        this.package,
        this.scheme,
        this.baseVersion,
        this.bump,
        this.bumpInput,
        this.gitRef,
        this.stage,
        this.prereleaseFormat,
        this.prefix,
        this.postfix,
        this.metadata,
        this.metadataFormat,
        this.parameter,
        this.write,
        this.outputFormats,
        this.outputFile,
        this.stageFile,
        this.forceVersion,
        this.commit,
        this.hotfix,
        this.tagPattern);

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddOptional("p", "package", () => this.package, x => this.package = x, "The package, e.g. nuget/Sundew.Base", defaultValueText: "package in versioneer.yml");
        argumentsBuilder.AddOptional(null, "scheme", () => this.scheme, x => this.scheme = x, "three-part, four-part or calendar:<pattern>; sets a new package's scheme, otherwise a check", defaultValueText: "scheme in versioneer.yml; three-part for a new package");
        argumentsBuilder.AddOptional("b", "base", () => this.baseVersion, x => this.baseVersion = x, "The base version, e.g. 1.2", defaultValueText: "base in versioneer.yml, else the server's current line");
        argumentsBuilder.AddOptional(null, "bump", () => this.bump, x => this.bump = x, "Starts a new line: patch, minor or major", defaultValueText: "from bump in versioneer.yml");
        argumentsBuilder.AddOptional("bi", "bump-input", () => this.bumpInput, x => this.bumpInput = x, "The text the bump regexes match; <file reads a file", defaultValueText: "the commit message");
        argumentsBuilder.AddOptional("r", "ref", () => this.gitRef, x => this.gitRef = x, "The git ref the stages are matched against", defaultValueText: "from the CI system, else git");
        argumentsBuilder.AddOptional("s", "stage", () => this.stage, x => this.stage = x, "Uses this stage instead of matching the ref");
        argumentsBuilder.AddOptional("sf", "stage-file", () => this.stageFile, x => this.stageFile = x, "Takes the stage from the file spt stage --stage-file wrote, instead of matching the ref; not with --stage or --ref");
        argumentsBuilder.AddOptional("fv", "force-version", () => this.forceVersion, x => this.forceVersion = x, "On a stable stage, records this version like vnr record instead of allocating one, and fails if it is taken; a prerelease stage ignores it; blank is none (e.g. SPP_FORCE_VERSION_IF_SET)");
        argumentsBuilder.AddOptional(null, "commit", () => this.commit, x => this.commit = x, "The commit the version is built from: a full commit name or a revision", defaultValueText: "git's HEAD, else the CI's commit");
        argumentsBuilder.AddOptional(null, "hotfix", () => this.hotfix, x => this.hotfix = x, "For a prerelease, whether the build is a hotfix of its release base, previewing its next patch (patch step above 1): blank looks on the stage's hotfix branches only (its pattern's Hotfix group), auto on any branch, true and false decide without looking; a stable build's hotfix is on vnr prepare's lease", defaultValueText: "as the stage says");
        argumentsBuilder.AddOptional(null, "tag-pattern", () => this.tagPattern, x => this.tagPattern = x, "The release tags when no version with a commit is on the history, for the hotfix of a prerelease; a git glob, the version follows the text before the first wildcard", defaultValueText: ReleaseBase.DefaultTagPattern);
        argumentsBuilder.AddOptional(null, "prerelease-format", () => this.prereleaseFormat, x => this.prereleaseFormat = x, "The prerelease format, e.g. u{DateTime}-{Stage}; makes the build a prerelease");
        argumentsBuilder.AddOptional("pp", "prerelease-prefix", () => this.prefix, x => this.prefix = x, "The prerelease prefix");
        argumentsBuilder.AddOptional("ps", "prerelease-postfix", () => this.postfix, x => this.postfix = x, "The prerelease postfix");
        argumentsBuilder.AddOptional("m", "metadata", () => this.metadata, x => this.metadata = x, "The build metadata");
        argumentsBuilder.AddOptional(null, "metadata-format", () => this.metadataFormat, x => this.metadataFormat = x, "The metadata format");
        argumentsBuilder.AddOptional(null, "parameter", () => this.parameter, x => this.parameter = x, "The value of {Parameter}");
        argumentsBuilder.AddOptionalList("w", "write", this.write, "Manifests to write the version into: Directory.Build.props, *.csproj, Cargo.toml, package.json", defaultValueText: "write in versioneer.yml");
        OutputArguments.Configure(argumentsBuilder, this.outputFormats, () => this.outputFile, x => this.outputFile = x);
        this.server.Configure(argumentsBuilder);
    }
}
