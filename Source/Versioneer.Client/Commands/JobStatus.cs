// --------------------------------------------------------------------------------------------------------------------
// <copyright file="JobStatus.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

/// <summary>The status of the CI job <c>vnr conclude</c> runs in.</summary>
internal enum JobStatus
{
    /// <summary>The job succeeded so far.</summary>
    Success,

    /// <summary>A step failed.</summary>
    Failure,

    /// <summary>The job was cancelled.</summary>
    Cancelled,
}
