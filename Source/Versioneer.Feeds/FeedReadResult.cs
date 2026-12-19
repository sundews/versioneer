// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedReadResult.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds;

using System;
using System.Collections.Generic;

/// <summary>What a feed has for a package.</summary>
/// <param name="Type">The source type, e.g. <c>nuget-v3</c>.</param>
/// <param name="Url">The feed's URL, as given to the source (without <c>sparse+</c>).</param>
/// <param name="Name">The package's name in the feed.</param>
/// <param name="Found">Whether the feed knows the package. A package it doesn't know has no versions.</param>
/// <param name="Versions">The versions, each once, in the registry's order.</param>
/// <param name="Warnings">Things the caller should report, e.g. states that couldn't be read.</param>
/// <param name="StatesKnown">
/// Whether the versions' states and publish times are what the registry says. <c>false</c> when they couldn't be read
/// (a NuGet registration that failed): the versions are then reported as listed without publish times, and an
/// importer must not overwrite states it already has with them.
/// </param>
public sealed record FeedReadResult(string Type, Uri Url, string Name, bool Found, IReadOnlyList<FeedVersion> Versions, IReadOnlyList<string> Warnings, bool StatesKnown = true);
