// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VnrFeedsTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server.Development.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Cli;
using Versioneer.Client.Commands;
using Versioneer.Development.Testing;

/// <summary>
/// <c>vnr feeds list|add|remove|sync</c> and <c>vnr status</c> (ADR 0017): the argument handling against a fake
/// server, and the whole way against a real server that reads a fake registry.
/// </summary>
public sealed class VnrFeedsTests
{
    private string? directory;

    private string Directory => this.directory!;

    [Before(Test)]
    public void Initialize()
    {
        this.directory = System.IO.Directory.CreateTempSubdirectory("vnr-feeds-").FullName;
        File.WriteAllText(Path.Combine(this.Directory, "admin.pem"), TestKeys.Admin.ExportPkcs8PrivateKeyPem());
    }

    [After(Test)]
    public void Cleanup()
    {
        if (this.directory != null)
        {
            System.IO.Directory.Delete(this.directory, true);
            this.directory = null;
        }
    }

    [Test]
    public async Task Feeds_needs_a_sub_command_and_add_needs_from()
    {
        var none = await this.VnrAsync([], null, "feeds");
        var noFrom = await this.VnrAsync([], null, "feeds", "add", "-p", "nuget/Acme.Tool");
        var git = await this.VnrAsync(new() { ["VERSIONEER_SERVER"] = "https://versioneer.test/" }, null, "feeds", "add", "-p", "nuget/Acme.Tool", "--from", "git:origin");

        none.Code.Should().Be(1);
        none.Error.Should().Contain("feeds needs a sub-command: list, add, remove or sync.");
        noFrom.Code.Should().Be(1);
        noFrom.Error.Should().Contain("from");
        git.Code.Should().Be(1);
        git.Error.Should().Contain("vnr: A git source isn't a feed");
    }

    [Test]
    public async Task Add_takes_the_package_and_server_from_versioneer_yml_and_several_stages()
    {
        File.WriteAllText(Path.Combine(this.Directory, "versioneer.yml"), "server: https://versioneer.test/\npackage: nuget/Acme.Tool\n");
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        using var server = new FakeServer(requests, request => request.Method == HttpMethod.Get
            ? "[]"
            : """[{"type":"nuget-v3","url":"https://api.nuget.org/v3/index.json","name":null,"stages":["production","test"],"feed":"nuget-v3:https://api.nuget.org/v3/index.json"}]""");

        var add = await this.VnrAsync([], server, "feeds", "add", "--stage", "production", "--from", "nuget-v3", "--stage", "test", "-s", "production");

        add.Code.Should().Be(0, add.Error);
        requests.Select(x => (x.Method, x.Path)).Should().Equal((HttpMethod.Get, "/v1/packages/nuget/Acme.Tool/feeds"), (HttpMethod.Put, "/v1/packages/nuget/Acme.Tool/feeds"));
        requests[1].Body.Should().Be("""{"feeds":[{"type":"nuget-v3","url":"https://api.nuget.org/v3/index.json","stages":["production","test"]}]}""");
        add.Out.Trim().Should().Be("nuget-v3:https://api.nuget.org/v3/index.json  stages production, test");
    }

    [Test]
    [RequiresPostgres]
    public async Task Feeds_are_added_listed_replaced_and_removed()
    {
        await using var context = await FeedTestContext.StartAsync();
        var npm = context.Registry.NpmUrl + "/";
        var other = "https://npm.example.test/";
        var admin = this.Admin(context);

        var add = await this.VnrAsync(admin, null, "feeds", "add", "-p", "semver/vnr-tool", "--from", $"npm:{context.Registry.NpmUrl}");
        var addOther = await this.VnrAsync(admin, null, "feeds", "add", "-p", "semver/vnr-tool", "--from", $"npm:{other}", "--name", "@acme/vnr-tool", "-s", "production");
        var replace = await this.VnrAsync(admin, null, "feeds", "add", "-p", "semver/vnr-tool", "--from", $"npm:{context.Registry.NpmUrl}", "-s", "test");
        var list = await this.VnrAsync(Anonymous(context), null, "feeds", "list", "-p", "semver/vnr-tool");
        var remove = await this.VnrAsync(admin, null, "feeds", "remove", "-p", "semver/vnr-tool", "--from", $"npm:{other}", "--name", "@acme/vnr-tool");
        var removeAgain = await this.VnrAsync(admin, null, "feeds", "remove", "-p", "semver/vnr-tool", "--from", $"npm:{other}", "--name", "@acme/vnr-tool");
        var afterRemove = await this.VnrAsync(admin, null, "feeds", "list", "-p", "semver/vnr-tool");
        var anonymousAdd = await this.VnrAsync(Anonymous(context), null, "feeds", "add", "-p", "semver/vnr-tool", "--from", "npm");
        var missing = await this.VnrAsync(admin, null, "feeds", "list", "-p", "semver/no-such-tool");

        add.Code.Should().Be(0, add.Error);
        add.Error.Should().Contain($"Added npm:{npm} (all stages) for semver/vnr-tool.");
        add.Out.Trim().Should().Be($"npm:{npm}  all stages");
        addOther.Code.Should().Be(0, addOther.Error);
        replace.Code.Should().Be(0, replace.Error);
        replace.Error.Should().Contain($"Replaced npm:{npm} (stages test) for semver/vnr-tool.");
        list.Code.Should().Be(0, list.Error);
        list.Out.Should().Be(Lines($"npm:{npm}  stages test", $"npm:{other}#@acme/vnr-tool  stages production"));
        remove.Code.Should().Be(0, remove.Error);
        remove.Out.Should().Be(Lines($"npm:{npm}  stages test"));
        removeAgain.Code.Should().Be(1);
        removeAgain.Error.Should().Contain($"vnr: npm:{other}#@acme/vnr-tool isn't an expected feed of semver/vnr-tool; it has npm:{npm}.");
        afterRemove.Out.Should().Be(remove.Out);
        anonymousAdd.Code.Should().Be(1);
        anonymousAdd.Error.Should().Contain("(401)");
        missing.Code.Should().Be(1);
        missing.Error.Should().Contain("PackageNotFound (404)");
    }

    [Test]
    [RequiresPostgres]
    public async Task Sync_after_an_external_push_marks_allocations_seen_and_status_shows_it()
    {
        await using var context = await FeedTestContext.StartAsync();
        var registry = context.Registry;
        var npm = registry.NpmUrl + "/";
        var admin = this.Admin(context);
        registry.AddNpm("synced-tool", "1.0.0");
        await this.VnrAsync(admin, null, "feeds", "add", "-p", "semver/synced-tool", "--from", $"npm:{registry.NpmUrl}");

        var first = await this.VnrAsync(admin, null, "feeds", "sync", "-p", "semver/synced-tool");
        var allocated = await context.NextAsync("semver/synced-tool", "1.0");
        var before = await this.VnrAsync(admin, null, "status", "1.0.1", "-p", "semver/synced-tool");
        registry.AddNpm("synced-tool", "1.0.1", "1.0.2");
        var second = await this.VnrAsync(admin, null, "feeds", "sync", "-p", "semver/synced-tool");
        var seen = await this.VnrAsync(admin, null, "status", "1.0.1", "-p", "semver/synced-tool");
        var observed = await this.VnrAsync(admin, null, "status", "1.0.2", "-p", "semver/synced-tool");
        var never = await this.VnrAsync(admin, null, "status", "9.9.9", "-p", "semver/synced-tool");
        var next = await context.NextAsync("semver/synced-tool", null);

        first.Code.Should().Be(0, first.Error);
        first.Out.Should().Be(Lines($"npm:{npm}: found, 1 version(s), 1 new", "semver/synced-tool: 0 allocation(s) now seen."));
        allocated.Should().Be("1.0.1", "1.0.0 is on the feed");
        before.Code.Should().Be(0, before.Error);
        before.Out.Should().StartWith("semver/synced-tool 1.0.1: allocated");
        second.Code.Should().Be(0, second.Error);
        second.Out.Should().Be(Lines($"npm:{npm}: found, 3 version(s), 2 new", "semver/synced-tool: 1 allocation(s) now seen."));
        seen.Code.Should().Be(0, seen.Error);
        seen.Out.Should().StartWith("semver/synced-tool 1.0.1: seen").And.Contain($"seen on npm:{npm}");
        observed.Code.Should().Be(0, observed.Error);
        observed.Out.Should().StartWith("semver/synced-tool 1.0.2: observed");
        never.Code.Should().Be(VersionCommands.NotFound);
        never.Out.Trim().Should().Be("semver/synced-tool 9.9.9: not found (never allocated, imported or seen on a feed)");
        next.Should().Be("1.0.3", "1.0.2 was pushed outside Versioneer");
    }

    [Test]
    [RequiresPostgres]
    public async Task Sync_fails_when_no_feed_can_be_read_and_unknown_is_a_status()
    {
        await using var context = await FeedTestContext.StartAsync();
        var admin = this.Admin(context);

        // localhost isn't on the allow-list (127.0.0.1 is).
        var refused = context.Registry.NpmUrl.Replace("127.0.0.1", "localhost", StringComparison.Ordinal);
        await this.VnrAsync(admin, null, "feeds", "add", "-p", "semver/unread-tool", "--from", $"npm:{refused}");
        await context.NextAsync("semver/unread-tool", "1.0");
        var (allocationId, _, _, _) = await context.AllocationAsync("unread-tool", "1.0.0");
        await context.ExecuteAsync("update allocations set feed_status = 'unknown' where id = $1", allocationId);
        await context.NextAsync("semver/no-feeds", "1.0");

        var sync = await this.VnrAsync(admin, null, "feeds", "sync", "-p", "semver/unread-tool");
        var unknown = await this.VnrAsync(admin, null, "status", "1.0.0", "-p", "semver/unread-tool");
        var noFeeds = await this.VnrAsync(admin, null, "feeds", "sync", "-p", "semver/no-feeds");
        var noFeedsList = await this.VnrAsync(admin, null, "feeds", "list", "-p", "semver/no-feeds");

        sync.Code.Should().Be(1);
        sync.Out.Should().Contain($"npm:{refused}/: can't be read:").And.Contain("semver/unread-tool: 0 allocation(s) now seen.");
        sync.Error.Should().Contain("no expected feed of semver/unread-tool could be read");
        unknown.Code.Should().Be(0, unknown.Error);
        unknown.Out.Should().StartWith("semver/unread-tool 1.0.0: unknown");
        noFeeds.Code.Should().Be(0, noFeeds.Error);
        noFeeds.Error.Should().Contain("semver/no-feeds has no expected feeds; nothing to sync.");
        noFeedsList.Code.Should().Be(0, noFeedsList.Error);
        noFeedsList.Out.Should().BeEmpty();
        noFeedsList.Error.Should().Contain("semver/no-feeds has no expected feeds.");
    }

    private static string Lines(params string[] lines) => string.Concat(lines.Select(x => x + Environment.NewLine));

    private static Dictionary<string, string?> Anonymous(FeedTestContext context) => new()
    {
        ["VERSIONEER_SERVER"] = context.Server.Client.BaseAddress!.ToString(),
    };

    private Dictionary<string, string?> Admin(FeedTestContext context) => new()
    {
        ["VERSIONEER_SERVER"] = context.Server.Client.BaseAddress!.ToString(),
        ["VERSIONEER_KEY_ID"] = "admin",
        ["VERSIONEER_PRIVATE_KEY"] = Path.Combine(this.Directory, "admin.pem"),
    };

    private async Task<(int Code, string Out, string Error)> VnrAsync(Dictionary<string, string?> environment, HttpMessageHandler? handler, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var context = new CommandContext
        {
            Out = output,
            Error = error,
            Environment = name => environment.GetValueOrDefault(name),
            WorkingDirectory = this.Directory,
            Handler = handler,
            Delay = (_, _) => Task.CompletedTask,
        };
        var code = await Program.RunAsync(args, context, CancellationToken.None);
        return (code, output.ToString(), error.ToString());
    }

    /// <summary>Answers every request with JSON, and remembers them with their bodies.</summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        private readonly List<(HttpMethod Method, string Path, string? Body)> requests;
        private readonly Func<HttpRequestMessage, string> answer;

        public FakeServer(List<(HttpMethod Method, string Path, string? Body)> requests, Func<HttpRequestMessage, string> answer)
        {
            this.requests = requests;
            this.answer = answer;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            this.requests.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(this.answer(request), Encoding.UTF8, "application/json"),
                RequestMessage = request,
            };
        }
    }
}
