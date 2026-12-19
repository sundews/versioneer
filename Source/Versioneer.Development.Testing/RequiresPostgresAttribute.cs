// --------------------------------------------------------------------------------------------------------------------
// <copyright file="RequiresPostgresAttribute.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.Testing;

using System;
using System.Threading.Tasks;
using TUnit.Core;

/// <summary>Skips a test that needs PostgreSQL when none is configured (<see cref="TestDatabase"/>).</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false)]
public sealed class RequiresPostgresAttribute : SkipAttribute
{
    public RequiresPostgresAttribute()
        : base(TestDatabase.SkipReason)
    {
    }

    public override Task<bool> ShouldSkip(TestRegisteredContext context) => Task.FromResult(TestDatabase.AdminConnectionString == null);
}
