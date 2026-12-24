// --------------------------------------------------------------------------------------------------------------------
// <copyright file="DatabaseLock.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Infrastructure;

/// <summary>The locks <see cref="VersioneerDatabase.LockAsync"/> takes. The values are PostgreSQL's advisory lock keys: arbitrary, but fixed.</summary>
internal enum DatabaseLock : long
{
    /// <summary>The migrations: "version" in a number.</summary>
    Migrations = 0x76657273696F6E,

    /// <summary>The claims and trust policies: "claims" in a number.</summary>
    Claims = 0x636C61696D73,
}
