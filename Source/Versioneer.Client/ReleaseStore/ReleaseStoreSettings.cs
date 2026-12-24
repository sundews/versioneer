// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ReleaseStoreSettings.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

/// <summary>What a release store is created for.</summary>
/// <param name="Directory">A folder in the repository that is built.</param>
/// <param name="Naming">How release tags and pending markers are named, and the remote.</param>
internal sealed record ReleaseStoreSettings(string Directory, ReleaseNaming Naming);
