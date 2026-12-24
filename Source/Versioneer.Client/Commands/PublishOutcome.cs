// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PublishOutcome.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

/// <summary>How the publish of a reserved version ended, as <c>vnr complete --publish-outcome</c> gives it.</summary>
internal enum PublishOutcome
{
    /// <summary>The version was published: its pending marker becomes a release tag.</summary>
    Success,

    /// <summary>Publishing was skipped: this attempt's own marker is deleted.</summary>
    Skipped,

    /// <summary>Publishing failed: the marker is kept, so a re-run reuses the version.</summary>
    Failure,

    /// <summary>Publishing was cancelled: the marker is kept.</summary>
    Cancelled,

    /// <summary>The outcome is blank or unknown: the marker is kept.</summary>
    Unknown,
}
