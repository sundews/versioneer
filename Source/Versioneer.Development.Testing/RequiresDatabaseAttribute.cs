// --------------------------------------------------------------------------------------------------------------------
// <copyright file="RequiresDatabaseAttribute.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.Testing;

using System;
using System.Threading.Tasks;
using TUnit.Core;
using Versioneer.Infrastructure;

/// <summary>Skips a test when its database server isn't configured (<see cref="TestDatabase"/>).</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false)]
public sealed class RequiresDatabaseAttribute : SkipAttribute
{
    public RequiresDatabaseAttribute()
        : this(TestDatabase.Provider)
    {
    }

    public RequiresDatabaseAttribute(DatabaseProvider provider)
        : base(TestDatabase.SkipReason(provider))
    {
        this.Provider = provider;
    }

    public DatabaseProvider Provider { get; }

    public override Task<bool> ShouldSkip(TestRegisteredContext context) => Task.FromResult(!TestDatabase.IsConfigured(this.Provider));
}
