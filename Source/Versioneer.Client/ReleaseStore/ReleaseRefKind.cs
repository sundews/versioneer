// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseRefKind.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

/// <summary>What a ref that holds a version is.</summary>
internal enum ReleaseRefKind
{
    /// <summary>A release tag, e.g. <c>refs/tags/v.1.3.20</c>: the version is released.</summary>
    Release,

    /// <summary>A pending marker, e.g. <c>refs/versioneer/pending/v.1.3.20</c>: the version is reserved by a run.</summary>
    Pending,
}
