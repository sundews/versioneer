// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PublishOutcomeTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Client.Commands;

/// <summary><c>vnr complete --publish-outcome</c> as the CI systems spell it.</summary>
public sealed class PublishOutcomeTests
{
    [Test]
    [Arguments("success", nameof(PublishOutcome.Success))]
    [Arguments("Succeeded", nameof(PublishOutcome.Success))]
    [Arguments("SucceededWithIssues", nameof(PublishOutcome.Success))]
    [Arguments(" SUCCESS ", nameof(PublishOutcome.Success))]
    [Arguments("skipped", nameof(PublishOutcome.Skipped))]
    [Arguments("Skipped", nameof(PublishOutcome.Skipped))]
    [Arguments("failure", nameof(PublishOutcome.Failure))]
    [Arguments("Failed", nameof(PublishOutcome.Failure))]
    [Arguments("cancelled", nameof(PublishOutcome.Cancelled))]
    [Arguments("Canceled", nameof(PublishOutcome.Cancelled))]
    public async Task Every_spelling_is_read(string value, string outcome)
    {
        var logged = new List<string>();

        PublishOutcomes.Parse(value, logged.Add).Should().Be(Enum.Parse<PublishOutcome>(outcome));
        logged.Should().BeEmpty();
        await Task.CompletedTask;
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("  ")]
    public async Task Blank_is_unknown_without_a_warning(string? value)
    {
        var logged = new List<string>();

        PublishOutcomes.Parse(value, logged.Add).Should().Be(PublishOutcome.Unknown);
        logged.Should().BeEmpty();
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("succeed")]
    [Arguments("neutral")]
    public async Task Anything_else_is_unknown_with_a_warning(string value)
    {
        var logged = new List<string>();

        PublishOutcomes.Parse(value, logged.Add).Should().Be(PublishOutcome.Unknown);
        logged.Should().ContainSingle().Which.Should().Be($"vnr: warning: the publish outcome '{value}' is unknown (expected success, skipped, failure or cancelled), so it counts as unknown.");
        PublishOutcomes.Parse(value).Should().Be(PublishOutcome.Unknown, "the warning is optional");
        await Task.CompletedTask;
    }
}
