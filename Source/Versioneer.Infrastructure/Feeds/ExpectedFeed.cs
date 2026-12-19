// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ExpectedFeed.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Feeds;

using System;
using System.Collections.Generic;
using System.Linq;
using Versioneer.Infrastructure.Packages;

/// <summary>A feed a package's versions are expected on (ADR 0017).</summary>
/// <param name="Type">The source type: <c>nuget-v3</c>, <c>npm</c> or <c>cargo-sparse</c>.</param>
/// <param name="Url">The canonical URL (ADR 0016).</param>
/// <param name="Name">The name in the feed, when it isn't the package's default; else <c>null</c>.</param>
/// <param name="Stages">The stages whose versions are expected there, or <c>null</c> for every stage.</param>
public sealed record ExpectedFeed(string Type, string Url, string? Name = null, IReadOnlyList<string>? Stages = null)
{
    /// <summary>The default expected feed of a new <c>nuget</c> package: nuget.org (ADR 0017).</summary>
    public static readonly ExpectedFeed NuGetOrg = new("nuget-v3", "https://api.nuget.org/v3/index.json");

    /// <summary>
    /// Gets the feed ID, <c>type:url</c> or <c>type:url#name</c>: the <c>observations.feed</c> of its versions, the same
    /// as <see cref="ImportSource.FeedId"/>.
    /// </summary>
    public string Feed => new ImportSource(this.Type, this.Url, this.Name).FeedId;

    /// <summary>Gets whether versions of a stage are expected on the feed.</summary>
    /// <param name="stage">The stage.</param>
    /// <returns><c>true</c> when <see cref="Stages"/> is <c>null</c> or contains the stage.</returns>
    public bool AppliesTo(string stage) => this.Stages == null || this.Stages.Contains(stage, StringComparer.Ordinal);
}

/// <summary>An allocation's feed status (plan §4): the values of <c>allocations.feed_status</c>.</summary>
public static class FeedStatus
{
    /// <summary>Handed out; not seen on a feed yet.</summary>
    public const string Allocated = "allocated";

    /// <summary>Seen on an expected feed, in any state.</summary>
    public const string Seen = "seen";

    /// <summary>Not seen on any expected feed that could be read by the last check.</summary>
    public const string Gap = "gap";

    /// <summary>On no feed that could be read.</summary>
    public const string Unknown = "unknown";

    /// <summary>Gets every status.</summary>
    public static IReadOnlyList<string> All { get; } = [Allocated, Seen, Gap, Unknown];
}

/// <summary>An allocation, as the watcher's checks need it.</summary>
/// <param name="Id">The allocation's ID.</param>
/// <param name="PackageId">The package's ID.</param>
/// <param name="Ecosystem">The package's ecosystem.</param>
/// <param name="PackageName">The package's name as first sent.</param>
/// <param name="Version">The normalized version.</param>
/// <param name="FullVersion">The version with metadata.</param>
/// <param name="Stage">The stage that asked for it.</param>
/// <param name="Status">Its feed status (<see cref="FeedStatus"/>).</param>
/// <param name="CreatedAt">When it was allocated (database clock).</param>
/// <param name="FeedCheckedAt">When the feeds were last checked for it, or <c>null</c>.</param>
/// <param name="FeedSeenAt">When it was first seen on a feed, or <c>null</c>.</param>
public sealed record FeedAllocation(
    long Id,
    long PackageId,
    string Ecosystem,
    string PackageName,
    string Version,
    string FullVersion,
    string Stage,
    string Status,
    DateTime CreatedAt,
    DateTime? FeedCheckedAt,
    DateTime? FeedSeenAt);

/// <summary>What recording a feed's versions found.</summary>
/// <param name="New">How many versions were new for the feed.</param>
/// <param name="Known">How many were known, whether or not their state or publish time changed.</param>
/// <param name="Skipped">Versions that weren't recorded (<c>InvalidState</c>, <c>InvalidVersion</c>).</param>
public sealed record ObservationResult(int New, int Known, IReadOnlyList<SkippedVersion> Skipped);
