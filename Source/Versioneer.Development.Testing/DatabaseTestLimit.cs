// --------------------------------------------------------------------------------------------------------------------
// <copyright file="DatabaseTestLimit.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.Testing;

using TUnit.Core.Interfaces;

/// <summary>
/// How many tests of one database test project run at once. TUnit runs tests in parallel; with
/// <see cref="ScratchDatabase.MaxPoolSize"/> this keeps both database test projects together below PostgreSQL's default
/// limit of 100 connections. Applied with <c>[assembly: ParallelLimiter&lt;DatabaseTestLimit&gt;]</c>.
/// </summary>
public sealed class DatabaseTestLimit : IParallelLimit
{
    public int Limit => 3;
}
