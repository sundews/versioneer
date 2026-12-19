// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersionVerbs.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Cli.Verbs;

using System.Collections.Generic;
using System.Globalization;
using Sundew.CommandLine;
using Versioneer.Client.Commands;

/// <summary>Marker for the verbs that read or record versions.</summary>
internal static class VersionVerbs
{
}

/// <summary><c>vnr record</c>.</summary>
internal sealed class RecordVerb : IVerb
{
    private readonly ServerArguments server = new();
    private readonly List<string> write = [];
    private readonly List<string> outputFormats = [];
    private string version = string.Empty;
    private string? package;
    private string? scheme;
    private string? stage;
    private string? metadata;
    private string? outputFile;
    private string? commit;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "record";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Records a version chosen outside Versioneer (forced, or set by hand during an outage), so the counter counts it";

    /// <summary>Gets the options.</summary>
    public RecordOptions Options => new(this.server.Options, this.version, this.package, this.scheme, this.stage, this.metadata, this.write, this.outputFormats, this.outputFile, this.commit);

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequiredValue("version", () => this.version, x => this.version = x, "The stable version, e.g. 1.2.9");
        argumentsBuilder.AddOptional("p", "package", () => this.package, x => this.package = x, "The package", defaultValueText: "package in versioneer.yml");
        argumentsBuilder.AddOptional(null, "scheme", () => this.scheme, x => this.scheme = x, "The scheme, as a check", defaultValueText: "scheme in versioneer.yml");
        argumentsBuilder.AddOptional("s", "stage", () => this.stage, x => this.stage = x, "The stage, for the history");
        argumentsBuilder.AddOptional("m", "metadata", () => this.metadata, x => this.metadata = x, "Build metadata to add");
        argumentsBuilder.AddOptional(null, "commit", () => this.commit, x => this.commit = x, "The commit the version is built from: a full commit name or a revision", defaultValueText: "git's HEAD, else the CI's commit");
        argumentsBuilder.AddOptionalList("w", "write", this.write, "Manifests to write the version into", defaultValueText: "write in versioneer.yml");
        OutputArguments.Configure(argumentsBuilder, this.outputFormats, () => this.outputFile, x => this.outputFile = x);
        this.server.Configure(argumentsBuilder);
    }
}

/// <summary><c>vnr latest</c>.</summary>
internal sealed class LatestVerb : IVerb
{
    private readonly ServerArguments server = new();
    private string? package;
    private string? line;
    private bool prerelease;
    private bool seen;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "latest";

    /// <inheritdoc/>
    public string? ShortName => "l";

    /// <inheritdoc/>
    public string HelpText => "Prints the latest version (exit code 2 when there is none)";

    /// <summary>Gets the options.</summary>
    public LatestOptions Options => new(this.server.Options, this.package, this.line, this.prerelease, this.seen);

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddOptional("p", "package", () => this.package, x => this.package = x, "The package", defaultValueText: "package in versioneer.yml");
        argumentsBuilder.AddOptional(null, "line", () => this.line, x => this.line = x, "Only this line, e.g. 1.2", defaultValueText: "the whole package");
        argumentsBuilder.AddSwitch(null, "prerelease", this.prerelease, x => this.prerelease = x, "Counts prereleases too");
        argumentsBuilder.AddSwitch(null, "seen", this.seen, x => this.seen = x, "Counts only versions seen on an expected feed");
        this.server.Configure(argumentsBuilder);
    }
}

/// <summary><c>vnr status</c>.</summary>
internal sealed class StatusVerb : IVerb
{
    private readonly ServerArguments server = new();
    private string? version;
    private string? package;
    private int count = 10;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "status";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Shows a version's status (allocated, seen, gap, unknown or observed; exit code 2 when never seen), or the package's scheme, line and recent versions";

    /// <summary>Gets the options.</summary>
    public StatusOptions Options => new(this.server.Options, this.version, this.package, this.count);

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddOptionalValue("version", () => this.version, x => this.version = x, "The version to look up", defaultValueText: "the package");
        argumentsBuilder.AddOptional("p", "package", () => this.package, x => this.package = x, "The package", defaultValueText: "package in versioneer.yml");
        argumentsBuilder.AddOptional(
            null,
            "count",
            ci => this.count.ToString(ci),
            (x, ci) => this.count = int.Parse(x, NumberStyles.None, ci),
            "How many recent versions to list",
            defaultValueText: "10");
        this.server.Configure(argumentsBuilder);
    }
}

/// <summary><c>vnr import</c>.</summary>
internal sealed class ImportVerb : IVerb
{
    private readonly ServerArguments server = new();
    private string from = string.Empty;
    private string? package;
    private string? tagFormat;
    private string? feedName;
    private bool dryRun;
    private bool fetchOnServer;

    /// <inheritdoc/>
    public IVerb? NextVerb => null;

    /// <inheritdoc/>
    public string Name => "import";

    /// <inheritdoc/>
    public string? ShortName => null;

    /// <inheritdoc/>
    public string HelpText => "Imports existing versions from a NuGet, npm or Cargo feed (a private feed's credential from VERSIONEER_FEED_TOKEN, or VERSIONEER_FEED_USERNAME and VERSIONEER_FEED_PASSWORD), git tags or a version list (admin)";

    /// <summary>Gets the options.</summary>
    public ImportOptions Options => new(this.server.Options, this.from, this.package, this.tagFormat, this.dryRun, this.feedName, this.fetchOnServer);

    /// <inheritdoc/>
    public void Configure(IArgumentsBuilder argumentsBuilder)
    {
        argumentsBuilder.AddRequired(
            "f",
            "from",
            () => this.from,
            x => this.from = x,
            "nuget-v3[:<service index URL>], npm[:<registry URL>] or cargo-sparse[:<index URL>] (no URL: nuget.org, npmjs, crates.io); git:<remote or URL> (git: alone is origin); or file:<path> with one version per line or JSON");
        argumentsBuilder.AddOptional("p", "package", () => this.package, x => this.package = x, "The package", defaultValueText: "package in versioneer.yml");
        argumentsBuilder.AddOptional(null, "name", () => this.feedName, x => this.feedName = x, "The package's name in the feed, e.g. @acme/my-tool for semver/my-tool", defaultValueText: "the package's name");
        argumentsBuilder.AddOptional("t", "tag-format", () => this.tagFormat, x => this.tagFormat = x, "The tag format for git, e.g. v{Version} or SPP's v.{Version}", defaultValueText: "v{Version}");
        argumentsBuilder.AddSwitch(null, "dry-run", this.dryRun, x => this.dryRun = x, "Lists the versions (with their state and publish time) without sending them; needs no server");
        argumentsBuilder.AddSwitch(null, "fetch-on-server", this.fetchOnServer, x => this.fetchOnServer = x, "Has the server fetch the feed instead of vnr (feeds the server may reach only, with the credentials it stores)");
        this.server.Configure(argumentsBuilder);
    }
}
