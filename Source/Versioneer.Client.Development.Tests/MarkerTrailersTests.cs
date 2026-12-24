// --------------------------------------------------------------------------------------------------------------------
// <copyright file="MarkerTrailersTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Client.ReleaseStore;
using Versioneer.Client.Runs;

/// <summary>The <c>Versioneer-*</c> trailers of pending markers and release tags.</summary>
public sealed class MarkerTrailersTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

    [Test]
    public async Task Format_writes_the_subject_a_blank_line_and_one_line_per_trailer()
    {
        var trailers = new MarkerTrailers("github.com/owner/repo/123", 2, "1.3.10", Commit, "production", "minor");

        trailers.Format(MarkerTrailers.MarkerSubject("1.3.20")).Should().Be(
            "vnr pending release 1.3.20\n\n" +
            "Versioneer-Run: github.com/owner/repo/123\n" +
            "Versioneer-Run-Attempt: 2\n" +
            $"Versioneer-Base: 1.3.10 {Commit}\n" +
            "Versioneer-Stage: production\n" +
            "Versioneer-Bump: minor\n");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Without_a_run_attempt_or_base_only_the_base_is_written_as_none()
    {
        var trailers = MarkerTrailers.For(new RunIdentity("gitlab.com/a/b/7", null), null, null, null, null);

        var message = trailers.Format("1.0.0");

        message.Should().Be("1.0.0\n\nVersioneer-Run: gitlab.com/a/b/7\nVersioneer-Base: none\n");
        message.Should().NotContain(MarkerTrailers.RunAttemptKey, "without an attempt from CI nothing may match on the attempt alone");
        MarkerTrailers.Parse(message).Should().Be(trailers);
        MarkerTrailers.For(null, "1.0.0", Commit, "production", "none").Format("x").Should().NotContain(MarkerTrailers.RunKey);
        await Task.CompletedTask;
    }

    [Test]
    public async Task Format_and_Parse_round_trip_also_with_CRLF()
    {
        var trailers = new MarkerTrailers("dev.azure.com/org/Project/Repo/9", 3, "2.0.0", Commit, "release", "patch");
        var message = trailers.Format("2.0.1");

        MarkerTrailers.Parse(message).Should().Be(trailers);
        MarkerTrailers.Parse(message.Replace("\n", "\r\n", StringComparison.Ordinal)).Should().Be(trailers);
        await Task.CompletedTask;
    }

    [Test]
    public async Task Unknown_keys_and_other_lines_are_ignored_and_keys_are_case_insensitive()
    {
        var message = """
            1.3.20

            Some body text: with a colon.

            Signed-off-by: Someone <someone@example.com>
            versioneer-run: github.com/owner/repo/1
            Versioneer-Run-Attempt: x
            Versioneer-Base: 1.3.10
            Not a trailer line
            Versioneer-Future: whatever
            """;

        MarkerTrailers.Parse(message).Should().Be(new MarkerTrailers("github.com/owner/repo/1", null, "1.3.10", null, null, null));
        await Task.CompletedTask;
    }

    [Test]
    public async Task A_signature_after_the_trailers_is_left_out()
    {
        var message = "1.3.20\n\nVersioneer-Run: a/b/c\nVersioneer-Base: none\n-----BEGIN PGP SIGNATURE-----\n\nabc\n-----END PGP SIGNATURE-----\n";

        MarkerTrailers.Parse(message).Should().Be(new MarkerTrailers("a/b/c", null, null, null, null, null));
        await Task.CompletedTask;
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("1.3.20")]
    [Arguments("1.3.20\n")]
    [Arguments("Versioneer-Run: a/b/c\n")]
    [Arguments("1.3.20\n\nJust a body.\n")]
    [Arguments("1.3.20\n\nSigned-off-by: Someone <someone@example.com>\n")]
    public async Task A_message_without_a_trailer_paragraph_has_no_trailers(string? message)
    {
        MarkerTrailers.Parse(message).Should().BeNull();
        await Task.CompletedTask;
    }

    [Test]
    public async Task A_value_that_spans_lines_is_refused()
    {
        var format = () => new MarkerTrailers(null, null, null, null, "evil\nVersioneer-Run: x", null).Format("1.0.0");

        format.Should().Throw<ArgumentException>();
        await Task.CompletedTask;
    }
}
