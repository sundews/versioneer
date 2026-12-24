// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersioningError.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Domain.Versioning;

/// <summary>Why a build can't be numbered or a lease request was rejected. The names are part of the API, vnr's output and the test-case files.</summary>
public enum VersioningError
{
    /// <summary>The request is malformed, e.g. an unparseable base version or an unknown scheme.</summary>
    InvalidRequest,

    /// <summary>The package has no release yet, so a base version must be configured.</summary>
    BaseRequired,

    /// <summary>
    /// The package's scheme doesn't have the operation: a bump it lacks, such as <c>patch</c> in <c>three-part</c> (ADR
    /// 0010).
    /// </summary>
    OperationNotSupportedForScheme,

    /// <summary>The ecosystem doesn't support the scheme, e.g. four parts for strict SemVer.</summary>
    SchemeNotSupportedForEcosystem,

    /// <summary>The forced version already exists: as a release tag or a pending marker (ADR 0024).</summary>
    VersionExists,

    /// <summary>The forced version doesn't have the package's scheme's shape, or is in a future calendar period.</summary>
    VersionNotInScheme,

    /// <summary>A format string contains an unknown placeholder or is malformed.</summary>
    InvalidFormat,

    /// <summary>The computed version is not a valid version in the package's ecosystem.</summary>
    InvalidVersion,

    /// <summary>The ecosystem is unknown.</summary>
    UnknownEcosystem,

    /// <summary>The package name isn't valid in its ecosystem.</summary>
    InvalidPackageName,

    /// <summary>The lease has ended or lapsed (ADR 0022).</summary>
    LeaseEnded,

    /// <summary>The package has no lease with that ID (ADR 0022).</summary>
    LeaseNotFound,

    /// <summary>The lease belongs to another workload or run (ADR 0022).</summary>
    LeaseOwnedByAnotherRun,

    /// <summary>Only a workload identity (OIDC) may take a lease (ADR 0022).</summary>
    LeaseRequiresWorkload,

    /// <summary>
    /// The version would continue a line that another history continued already: a stable version in the target's
    /// <c>Major.Minor</c> is above the release base, or the package has releases but none on the build's history (ADR 0022).
    /// </summary>
    OutOfOrder,

    /// <summary>The client's commit differs from the commit in the CI's OIDC token (ADR 0022).</summary>
    CommitMismatch,

    /// <summary>
    /// A hotfix can't be made (ADR 0023): the package's patch step is 1, which leaves no room for hotfixes, there
    /// is no release base, or the build asks for a minor or major bump (a hotfix can only be a patch).
    /// </summary>
    HotfixNotAllowed,

    /// <summary>
    /// The room of the release base already holds a version (ADR 0023): another hotfix of the same release, made from a
    /// history that doesn't contain this build's.
    /// </summary>
    HotfixRoomTaken,

    /// <summary>The room of the release base is full (ADR 0023): its next patch is the next ordinary patch.</summary>
    HotfixRoomFull,
}
