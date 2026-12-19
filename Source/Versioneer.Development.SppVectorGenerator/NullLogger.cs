// --------------------------------------------------------------------------------------------------------------------
// <copyright file="NullLogger.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------
namespace Versioneer.Development.SppVectorGenerator;

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NuGet.Configuration;
using NuGet.Versioning;
using Sundew.Packaging.Versioning.Commands;
using Sundew.Packaging.Versioning.Logging;

/// <summary>Discards SPP's log output.</summary>
internal sealed class NullLogger : ILogger
{
    public void LogImportant(string message)
    {
    }

    public void LogInfo(string message)
    {
    }

    public void LogMessage(string message)
    {
    }

    public void LogWarning(string message)
    {
    }

    public void LogError(string message)
    {
    }
}
