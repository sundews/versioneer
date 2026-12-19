// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PackageInfo.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure.Packages;

using System;
using System.Collections.Generic;
using System.Linq;
using Versioneer.Domain.Versioning;

/// <summary>A package and its settings (plan §5.1).</summary>
/// <param name="Id">The ID.</param>
/// <param name="Ecosystem">The ecosystem.</param>
/// <param name="Name">The name as first sent.</param>
/// <param name="Scheme">The scheme, or <c>null</c>.</param>
/// <param name="CurrentLine">The current line, or <c>null</c>.</param>
/// <param name="IsPrivate">Whether reading its versions needs a token.</param>
/// <param name="AccountId">The account it was created under, or <c>null</c>.</param>
/// <param name="AccountName">That account's name.</param>
/// <param name="StableAllocationsPerHour">The per-line rate limit.</param>
/// <param name="HasExpectedFeed">Whether it has an expected feed.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="PatchStep">The step of the ordinary patches (ADR 0023): 1, 10 or 100.</param>
public sealed record PackageInfo(
    long Id,
    string Ecosystem,
    string Name,
    VersioningScheme? Scheme,
    Line? CurrentLine,
    bool IsPrivate,
    long? AccountId,
    string? AccountName,
    int StableAllocationsPerHour,
    bool HasExpectedFeed,
    DateTime CreatedAt,
    int PatchStep = PatchSteps.Default);

/// <summary>Changes to a package's settings; <c>null</c> leaves a setting as it is.</summary>
/// <param name="Scheme">A new scheme (ADR 0010).</param>
/// <param name="Line">The line to continue in after a scheme change, or a new current line.</param>
/// <param name="IsPrivate">Whether reading its versions needs a token.</param>
/// <param name="StableAllocationsPerHour">The per-line rate limit.</param>
/// <param name="PatchStep">The step of the ordinary patches (ADR 0023): 1, 10 or 100; more than 1 only in <c>three-part</c>.</param>
public sealed record PackageUpdate(VersioningScheme? Scheme = null, Line? Line = null, bool? IsPrivate = null, int? StableAllocationsPerHour = null, int? PatchStep = null);

/// <summary>
/// An allocated version in a package's history; in the list of releases (<see cref="PackageStore.ListReleasesAsync"/>)
/// also a version only imported or seen on a feed, with the status <c>observed</c>.
/// </summary>
/// <param name="Id">The allocation ID, used as the paging cursor; 0 for a version that was only observed.</param>
/// <param name="Version">The normalized version.</param>
/// <param name="FullVersion">The version with metadata.</param>
/// <param name="Line">Its line.</param>
/// <param name="Stage">The stage that asked for it.</param>
/// <param name="Bump">The bump that was asked for.</param>
/// <param name="Status"><c>allocated</c>, <c>seen</c>, <c>gap</c> or <c>unknown</c>.</param>
/// <param name="Actor">Who asked.</param>
/// <param name="CreatedAt">When it was allocated, or first observed.</param>
/// <param name="Commit">The commit it was built from (ADR 0021), or <c>null</c>.</param>
/// <param name="Seen">Whether it is known to be published: seen on an expected feed, or observed on any feed or import.</param>
/// <param name="AllocationId">
/// The allocation ID, which only grows; <c>null</c> for a version that was only observed.
/// </param>
public sealed record VersionEntry(
    long Id,
    string Version,
    string FullVersion,
    string Line,
    string Stage,
    string Bump,
    string Status,
    string? Actor,
    DateTime CreatedAt,
    string? Commit = null,
    bool Seen = false,
    long? AllocationId = null);

/// <summary>What Versioneer knows about one version.</summary>
/// <param name="Version">The normalized version.</param>
/// <param name="Status">
/// An allocation's feed status (<c>allocated</c>, <c>seen</c>, <c>gap</c> or <c>unknown</c>: on no feed that could be
/// read); <c>observed</c> for a version only seen on a feed or imported. <see cref="PackageStore.GetVersionAsync"/> also
/// says <c>unknown</c> for a version never seen, which <see cref="PackageStore.FindVersionAsync"/> answers with <c>null</c>.
/// </param>
/// <param name="Allocation">The allocation, if any.</param>
/// <param name="Feeds">The feeds or import sources it was observed on.</param>
public sealed record VersionLookup(string Version, string Status, VersionEntry? Allocation, IReadOnlyList<string> Feeds);

/// <summary>Where imported versions come from (plan §4.1).</summary>
/// <param name="Type">The source type, e.g. <c>npm</c>.</param>
/// <param name="Url">The registry URL, or <c>null</c> for <c>git</c> and <c>file</c>.</param>
/// <param name="Name">The name in the source, if it differs from the package name.</param>
public sealed record ImportSource(string Type, string? Url, string? Name)
{
    /// <summary>The source type of git tags, which only <c>vnr</c> reads.</summary>
    public const string Git = "git";

    /// <summary>The source type of a version list, which only <c>vnr</c> reads.</summary>
    public const string File = "file";

    /// <summary>The source types (ADR 0011).</summary>
    public static readonly IReadOnlySet<string> Types = new HashSet<string>(StringComparer.Ordinal)
    {
        "nuget-v3", "npm", "cargo-sparse", "pypi-simple", "maven", "oci", Git, File,
    };

    /// <summary>Gets the source types, sorted, for messages.</summary>
    public static string TypeList => string.Join(", ", Types.Order(StringComparer.Ordinal));

    /// <summary>Gets a value indicating whether the source is a registry feed rather than git tags or a file, which have no URL.</summary>
    public bool IsFeed => this.Type is not (Git or File);

    /// <summary>Gets the feed identity stored with the observations.</summary>
    public string FeedId => this.Name == null ? $"{this.Type}:{this.Url}" : $"{this.Type}:{this.Url}#{this.Name}";
}

/// <summary>A version to import.</summary>
/// <param name="Version">The version string from the registry.</param>
/// <param name="State">
/// <c>listed</c>, <c>unlisted</c>, <c>yanked</c> or <c>unpublished</c>; <c>null</c> when the state isn't known: a new
/// version is then imported as listed, and a known one keeps its state and publish time (ADR 0016).
/// </param>
/// <param name="PublishedAt">When it was published, if the registry says; <c>null</c> never overwrites a known publish time.</param>
/// <param name="Commit">
/// The commit it was built from, when the source knows it (git tags: the tagged commit, ADR 0021): a full commit name;
/// <c>null</c> never overwrites a known commit.
/// </param>
public sealed record ImportedVersion(string Version, string? State = null, DateTime? PublishedAt = null, string? Commit = null);

/// <summary>A version that wasn't imported.</summary>
/// <param name="Version">The version string.</param>
/// <param name="Reason">Why, e.g. <c>InvalidVersion</c>.</param>
public sealed record SkippedVersion(string Version, string Reason);

/// <summary>The result of an import.</summary>
/// <param name="Imported">How many versions were new.</param>
/// <param name="AlreadyKnown">How many were already imported from the same source, whether or not their state changed.</param>
/// <param name="Skipped">Versions that weren't imported.</param>
/// <param name="Line">The package's current line after the import.</param>
/// <param name="SuggestedScheme">The scheme the versions suggest; the import never sets it.</param>
/// <param name="Warnings">What the server reported while reading the feed itself, e.g. states that couldn't be read; <c>null</c> when the versions were sent.</param>
public sealed record ImportResult(int Imported, int AlreadyKnown, IReadOnlyList<SkippedVersion> Skipped, string? Line, string SuggestedScheme, IReadOnlyList<string>? Warnings = null);
