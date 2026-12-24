// --------------------------------------------------------------------------------------------------------------------
// <copyright file="StageNoneTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Client.Commands;
using Versioneer.Client.Runs;

/// <summary>
/// The built-in stage <c>none</c>: a prerelease with the default label for builds that publish nothing, unless
/// <c>versioneer.yml</c> has a stage named <c>none</c>. <c>vnr conclude</c> numbers it locally from the release tags and
/// markers, without the server, and <c>vnr prepare</c> takes no lease for it (ADR 0024).
/// </summary>
public sealed class StageNoneTests
{
    private const string Server = "https://versioneer.test/";

    private string? directory;

    private string Directory => this.directory!;

    [Before(Test)]
    public void CreateDirectory() => this.directory = System.IO.Directory.CreateTempSubdirectory("vnr-stage-none-").FullName;

    [After(Test)]
    public void DeleteDirectory()
    {
        if (this.directory != null)
        {
            System.IO.Directory.Delete(this.directory, true);
            this.directory = null;
        }
    }

    [Test]
    public async Task The_match_is_a_prerelease_with_the_default_label_and_sanitized_prefix_and_postfix()
    {
        StageMatcher.None("pre/x", "login/form", true).Should().Be(new StageMatch("none", false, null, "pre-x", "login-form", null, null, true));
        StageMatcher.None(string.Empty, null, false).Should().Be(new StageMatch("none", false, null, null, null, null, null));
        await Task.CompletedTask;
    }

    [Test]
    public async Task A_stage_file_named_none_without_a_configured_stage_builds_a_prerelease()
    {
        this.Write("versioneer.yml", "package: nuget/Acme.Tool\nbase: \"1.2\"\n");
        this.Write("stage.json", """{"schema":1,"stage":"none","versionStage":"","buildPromotion":"none","prefix":"","postfix":"login/form"}""");
        using var http = new FakeHttp();
        var (context, output, error) = this.Context(http);

        var code = await ConcludeCommand.RunAsync(context, Options() with { StageFile = "stage.json", OutputFormats = ["{FullVersion} {Stage} {IsStable} {Allocated}"] }, CancellationToken.None);
        var prepared = await PrepareCommand.RunAsync(context, new PrepareOptions(new ServerOptions(Server, "versioneer.yml"), "stage.json", OutputFormats: ["|{Lease} {Stage} {IsStable}"]), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        prepared.Should().Be(0, error.ToString());
        http.Requests.Should().Be(0, "the built-in stage none is numbered locally and takes no lease");
        output.ToString().Should().Be("1.2.0-u20261226-102030-none-login-form none false false|none none False");
        error.ToString().Should().Contain("Stage: none (built-in).").And.NotContain("warning");
    }

    [Test]
    public async Task A_stage_file_that_says_none_is_stable_gets_a_warning_and_a_prerelease()
    {
        this.Write("versioneer.yml", "package: nuget/Acme.Tool\nbase: \"1.2\"\n");
        this.Write("stage.json", """{"schema":1,"stage":"development","versionStage":"none","isStable":true}""");
        using var http = new FakeHttp();
        var (context, output, error) = this.Context(http);

        var code = await ConcludeCommand.RunAsync(context, Options() with { StageFile = "stage.json" }, CancellationToken.None);

        code.Should().Be(0, error.ToString());
        http.Requests.Should().Be(0);
        output.ToString().Trim().Should().Be("1.2.0-u20261226-102030-none");
        error.ToString().Should().Contain("vnr: warning: the stage file says none is stable, but the built-in stage none builds prereleases; add a stage named none to versioneer.yml to change that.");
    }

    [Test]
    public async Task A_configured_stage_named_none_wins_over_the_built_in_one()
    {
        this.Write("versioneer.yml", """
            package: nuget/Acme.Tool
            base: "1.2"
            stages:
              none: { prerelease: "ci{DateTime}", metadata: "from-yml" }
            """);
        this.Write("stage.json", """{"schema":1,"stage":"none","isStable":false}""");
        using var http = new FakeHttp();
        var (context, output, error) = this.Context(http);

        var fromFile = await ConcludeCommand.RunAsync(context, Options() with { StageFile = "stage.json", OutputFormats = ["{FullVersion}|"] }, CancellationToken.None);
        var fromOption = await ConcludeCommand.RunAsync(context, Options() with { Stage = "none", OutputFormats = ["{FullVersion}"] }, CancellationToken.None);

        fromFile.Should().Be(0, error.ToString());
        fromOption.Should().Be(0, error.ToString());
        output.ToString().Should().Be("1.2.0-ci20261226-102030+from-yml|1.2.0-ci20261226-102030+from-yml", "the configured stage's format and metadata count");
        error.ToString().Should().NotContain("built-in");
    }

    [Test]
    public async Task Stage_none_on_the_command_line_is_the_built_in_one_without_a_configured_stage()
    {
        this.Write("versioneer.yml", """
            package: nuget/Acme.Tool
            base: "2.0"
            stages:
              production: { match: "refs/heads/main" }
            """);
        using var http = new FakeHttp();
        var (context, output, error) = this.Context(http);

        var code = await ConcludeCommand.RunAsync(context, Options() with { Stage = "none", Bump = "minor" }, CancellationToken.None);

        code.Should().Be(0, error.ToString());
        http.Requests.Should().Be(0);
        output.ToString().Trim().Should().Be("2.1.0-u20261226-102030-none");
    }

    [Test]
    public async Task Only_lowercase_none_is_the_built_in_stage()
    {
        this.Write("versioneer.yml", "package: nuget/Acme.Tool\n");
        this.Write("stage.json", """{"schema":1,"stage":"None"}""");
        using var http = new FakeHttp();
        var (context, _, _) = this.Context(http);

        var fromFile = () => ConcludeCommand.RunAsync(context, Options() with { StageFile = "stage.json" }, CancellationToken.None);
        var fromOption = () => ConcludeCommand.RunAsync(context, Options() with { Stage = "NONE" }, CancellationToken.None);

        await fromFile.Should().ThrowAsync<FormatException>().WithMessage("The stage file 'stage.json' has no isStable, and versioneer.yml has no stage named 'None'.");
        await fromOption.Should().ThrowAsync<FormatException>().WithMessage("NONE builds stable versions, which are reserved under the lease vnr prepare takes, but --lease is 'none'.*", "an unknown stage on the command line is stable, as before");
        http.Requests.Should().Be(0);
    }

    private static ConcludeOptions Options() => new(new ServerOptions(Server, "versioneer.yml"), Leases.None);

    private void Write(string name, string content) => File.WriteAllText(Path.Combine(this.Directory, name), content);

    private (CommandContext Context, StringWriter Output, StringWriter Error) Context(HttpMessageHandler handler)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GITHUB_ACTIONS"] = "true",
            ["GITHUB_REF"] = "refs/heads/feature/x",
            ["GITHUB_RUN_ID"] = "1",
        };
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CommandContext
        {
            Out = output,
            Error = error,
            Environment = variables.GetValueOrDefault,
            WorkingDirectory = this.Directory,
            Handler = handler,
            Delay = (_, _) => Task.CompletedTask,
            UtcNow = () => new DateTime(2026, 12, 26, 10, 20, 30, DateTimeKind.Utc),
        };
        return (context, output, error);
    }

    /// <summary>Counts the requests: the built-in stage none asks the server nothing.</summary>
    private sealed class FakeHttp : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { RequestMessage = request });
        }
    }
}
