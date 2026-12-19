// --------------------------------------------------------------------------------------------------------------------
// <copyright file="ServerInfo.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server;

/// <summary>Describes the running server.</summary>
/// <param name="Name">The product name.</param>
/// <param name="Version">The server version.</param>
public sealed record ServerInfo(string Name, string Version);
