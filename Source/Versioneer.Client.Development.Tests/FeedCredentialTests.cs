// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedCredentialTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Client.Api;
using Versioneer.Client.Commands;
using Versioneer.Client.Import;
using Versioneer.Feeds;
using Versioneer.Feeds.Http;

/// <summary>
/// Feed credentials in <c>vnr</c> (ADR 0018): the imported feed's credential from the environment, and
/// <c>vnr feed-credentials</c> against a fake server. The secret never shows up in what <c>vnr</c> prints or throws.
/// </summary>
public sealed class FeedCredentialTests
{
    private const string Server = "https://versioneer.test/";
    private const string Secret = "s3cr3t-T0ken-42";

    private static readonly string BasicSecret = Convert.ToBase64String(Encoding.UTF8.GetBytes("vnr:" + Secret));

    [Test]
    public async Task A_token_is_sent_the_way_each_registry_takes_it()
    {
        var environment = Variables((FeedImport.TokenVariable, Secret));

        var nuget = FeedImport.Credential(FeedImport.Resolve("nuget-v3", "https://pkgs.example.test/acme/_packaging/feed/nuget/v3/index.json", "nuget/Acme.Tool", null), environment)!;
        var npm = FeedImport.Credential(FeedImport.Resolve("npm", "https://npm.example.test/acme/", "semver/x", null), environment)!;
        var cargo = FeedImport.Credential(FeedImport.Resolve("cargo-sparse", "sparse+https://cargo.example.test/index/", "semver/x", null), environment)!;

        nuget.Credential.Should().Be(new FeedCredential(new Uri("https://pkgs.example.test/"), FeedCredential.Basic, "vnr", Secret));
        nuget.Credential.Header().ToString().Should().Be("Basic " + BasicSecret);
        nuget.From.Should().Be("VERSIONEER_FEED_TOKEN");
        npm.Credential.Should().Be(new FeedCredential(new Uri("https://npm.example.test/"), FeedCredential.Bearer, null, Secret));
        npm.Credential.Header().ToString().Should().Be("Bearer " + Secret);
        cargo.Credential.Should().Be(new FeedCredential(new Uri("https://cargo.example.test/"), FeedCredential.Token, null, Secret));
        cargo.Credential.Header().ToString().Should().Be(Secret);
        await Task.CompletedTask;
    }

    [Test]
    public async Task A_credential_is_never_sent_to_a_public_registry_nobody_named()
    {
        var defaulted = FeedImport.Resolve("npm", null, "semver/x", null);

        var action = () => FeedImport.Credential(defaulted, Variables((FeedImport.TokenVariable, Secret)));

        action.Should().Throw<FormatException>().WithMessage("*no feed URL was given*registry.npmjs.org*").Which.Message.Should().NotContain(Secret);
        FeedImport.Credential(defaulted, Variables()).Should().BeNull();
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("cargo-sparse", "has space")]
    [Arguments("cargo-sparse", "with@at")]
    [Arguments("npm", "nön-ascii")]
    public async Task A_token_that_cannot_be_sent_is_refused_by_name_without_showing_it(string type, string token)
    {
        var target = FeedImport.Resolve(type, "https://private.example.test/feed/", "semver/x", null);

        var action = () => FeedImport.Credential(target, Variables((FeedImport.TokenVariable, token)));

        action.Should().Throw<FormatException>().WithMessage("VERSIONEER_FEED_TOKEN can't be sent as a*").Which.Message.Should().NotContain(token);
        await Task.CompletedTask;
    }

    [Test]
    public async Task A_user_name_and_password_are_sent_as_basic_to_every_registry()
    {
        var environment = Variables((FeedImport.UsernameVariable, " ci-bot "), (FeedImport.PasswordVariable, Secret), (FeedImport.TokenVariable, " "));

        var targets = new[]
        {
            FeedImport.Resolve("nuget-v3", "https://pkgs.example.test/v3/index.json", "nuget/Acme.Tool", null),
            FeedImport.Resolve("npm", "https://pkgs.example.test/npm/", "semver/x", null),
            FeedImport.Resolve("cargo-sparse", "https://pkgs.example.test/cargo/", "semver/x", null),
        };

        foreach (var target in targets)
        {
            var credential = FeedImport.Credential(target, environment)!;
            credential.Credential.Should().Be(new FeedCredential(new Uri("https://pkgs.example.test/"), FeedCredential.Basic, "ci-bot", Secret), "an empty token counts as not set");
            credential.From.Should().Be("VERSIONEER_FEED_USERNAME and VERSIONEER_FEED_PASSWORD");
        }

        await Task.CompletedTask;
    }

    [Test]
    public async Task Without_variables_there_is_no_credential_and_halves_or_mixes_are_explained_without_the_secret()
    {
        var target = FeedImport.Resolve("npm", "https://npm.example.test/", "semver/x", null);

        FeedImport.Credential(target, Variables()).Should().BeNull();
        FeedImport.Credential(target, Variables((FeedImport.TokenVariable, string.Empty), (FeedImport.UsernameVariable, "  "))).Should().BeNull();

        var usernameOnly = () => FeedImport.Credential(target, Variables((FeedImport.UsernameVariable, "ci")));
        var passwordOnly = () => FeedImport.Credential(target, Variables((FeedImport.PasswordVariable, Secret)));
        var both = () => FeedImport.Credential(target, Variables((FeedImport.TokenVariable, Secret), (FeedImport.UsernameVariable, "ci"), (FeedImport.PasswordVariable, Secret)));
        var colon = () => FeedImport.Credential(target, Variables((FeedImport.UsernameVariable, "c:i"), (FeedImport.PasswordVariable, Secret)));
        var lineBreak = () => FeedImport.Credential(target, Variables((FeedImport.TokenVariable, Secret + "\nmore")));

        usernameOnly.Should().Throw<FormatException>().WithMessage("VERSIONEER_FEED_USERNAME and VERSIONEER_FEED_PASSWORD go together*");
        passwordOnly.Should().Throw<FormatException>().Which.Message.Should().StartWith("VERSIONEER_FEED_USERNAME and VERSIONEER_FEED_PASSWORD go together").And.NotContain(Secret);
        both.Should().Throw<FormatException>().Which.Message.Should().StartWith("Set either VERSIONEER_FEED_TOKEN, or VERSIONEER_FEED_USERNAME with VERSIONEER_FEED_PASSWORD").And.NotContain(Secret);
        colon.Should().Throw<FormatException>().WithMessage("VERSIONEER_FEED_USERNAME can't have a ':'*");
        lineBreak.Should().Throw<FormatException>().Which.Message.Should().StartWith("VERSIONEER_FEED_TOKEN can't be sent as a").And.Contain("line break").And.NotContain(Secret);
        await Task.CompletedTask;
    }

    [Test]
    public async Task The_prefix_is_the_feed_origin_only()
    {
        var azure = FeedImport.Prefix(new Uri("https://pkgs.dev.azure.com/acme/_packaging/feed/nuget/v3/index.json"));
        var local = FeedImport.Prefix(new Uri("http://localhost:4873/npm/"));
        var credential = new FeedCredential(azure, FeedCredential.Bearer, null, Secret);

        azure.Should().Be(new Uri("https://pkgs.dev.azure.com/"));
        local.Should().Be(new Uri("http://localhost:4873/"));
        credential.Covers(new Uri("https://pkgs.dev.azure.com/acme/_packaging/feed/nuget/v3/flat2/x/index.json")).Should().BeTrue("the feed's resources on its origin");
        credential.Covers(new Uri("https://pkgs.dev.azure.com:8443/acme/")).Should().BeFalse("another port");
        credential.Covers(new Uri("http://pkgs.dev.azure.com/acme/")).Should().BeFalse("another scheme");
        credential.Covers(new Uri("https://cdn.dev.azure.com/acme/")).Should().BeFalse("another host");
        credential.Covers(new Uri("https://pkgs.dev.azure.com.evil.test/acme/")).Should().BeFalse("a host that only starts the same");
        credential.ToString().Should().NotContain(Secret);
        new FeedImportCredential(credential, FeedImport.TokenVariable).ToString().Should().NotContain(Secret);
        await Task.CompletedTask;
    }

    [Test]
    public async Task Import_sends_the_token_to_the_feed_origin_only_and_never_prints_it()
    {
        using var http = new FakeHttp(request => request.RequestUri!.Host switch
        {
            "npm.example.test" when request.Headers.Authorization?.ToString() != "Bearer " + Secret => new HttpResponseMessage(HttpStatusCode.Unauthorized),
            "npm.example.test" => Redirect("https://cdn.example.test/packuments/acme-cli"),
            "cdn.example.test" => Json(HttpStatusCode.OK, """{"name":"acme-cli","versions":{"1.0.0":{}},"time":{"1.0.0":"2026-01-01T00:00:00.000Z"}}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var (context, output, error) = Context(http, (FeedImport.TokenVariable, Secret));

        var code = await ImportCommand.RunAsync(context, new ImportOptions(new ServerOptions(), "npm:https://npm.example.test/npm", "semver/acme-cli", DryRun: true), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        output.ToString().Should().Be("1.0.0 published 2026-01-01T00:00:00Z" + System.Environment.NewLine);
        error.ToString().Should().Contain("Reading npm:https://npm.example.test/npm/ with the credential from VERSIONEER_FEED_TOKEN (bearer, for https://npm.example.test/ only).");
        http.Requests.Select(x => (x.Uri.Host, x.Authorization)).Should().Equal(("npm.example.test", "Bearer " + Secret), ("cdn.example.test", (string?)null));
        (output.ToString() + error.ToString()).Should().NotContain(Secret);
    }

    [Test]
    public async Task Import_sends_basic_vnr_token_to_NuGet_feeds()
    {
        using var http = new FakeHttp(request => request.Headers.Authorization?.ToString() != "Basic " + BasicSecret
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : request.RequestUri!.AbsolutePath switch
            {
                "/v3/index.json" => Json(HttpStatusCode.OK, """{"version":"3.0.0","resources":[{"@id":"https://nuget.example.test/v3/flat/","@type":"PackageBaseAddress/3.0.0"},{"@id":"https://nuget.example.test/v3/registration/","@type":"RegistrationsBaseUrl/3.6.0"}]}"""),
                "/v3/flat/acme.tool/index.json" => Json(HttpStatusCode.OK, """{"versions":["1.0.0"]}"""),
                "/v3/registration/acme.tool/index.json" => Json(HttpStatusCode.OK, """{"count":1,"items":[{"items":[{"catalogEntry":{"version":"1.0.0","listed":true,"published":"2026-01-10T08:00:00Z"}}]}]}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        var (context, output, error) = Context(http, (FeedImport.TokenVariable, Secret));

        var code = await ImportCommand.RunAsync(context, new ImportOptions(new ServerOptions(), "nuget-v3:https://nuget.example.test/v3/index.json", "nuget/Acme.Tool", DryRun: true), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        output.ToString().Should().Contain("1.0.0 published 2026-01-10T08:00:00Z");
        http.Requests.Should().HaveCount(3).And.OnlyContain(x => x.Authorization == "Basic " + BasicSecret);
        (output.ToString() + error.ToString()).Should().NotContain(Secret).And.NotContain(BasicSecret);
    }

    [Test]
    public async Task A_feed_that_answers_401_or_403_says_which_variables_to_set()
    {
        using var http = new FakeHttp(request => new HttpResponseMessage(request.RequestUri!.Host == "forbidden.example.test" ? HttpStatusCode.Forbidden : HttpStatusCode.Unauthorized));
        var (without, _, _) = Context(http);
        var (refused, _, _) = Context(http, (FeedImport.TokenVariable, Secret));

        var missing = () => ImportCommand.RunAsync(without, new ImportOptions(new ServerOptions(), "cargo-sparse:https://cargo.example.test/index/", "semver/x", DryRun: true), CancellationToken.None);
        var wrong = () => ImportCommand.RunAsync(refused, new ImportOptions(new ServerOptions(), "npm:https://forbidden.example.test/", "semver/x", DryRun: true), CancellationToken.None);

        var missingError = (await missing.Should().ThrowAsync<FeedException>()).Which;
        missingError.Error.Should().Be(FeedError.Unauthorized);
        missingError.Message.Should().Be("https://cargo.example.test/index/1/x answered 401 Unauthorized. The feed wants credentials: set VERSIONEER_FEED_TOKEN (a token, sent as the Authorization header as it is), or VERSIONEER_FEED_USERNAME and VERSIONEER_FEED_PASSWORD (sent as basic). They are sent to https://cargo.example.test/ only.");
        var wrongError = (await wrong.Should().ThrowAsync<FeedException>()).Which;
        wrongError.Message.Should().Be("https://forbidden.example.test/x answered 403 Forbidden. The feed refused the credential from VERSIONEER_FEED_TOKEN (sent as bearer to https://forbidden.example.test/): check that it may read the feed.");
        wrongError.ToString().Should().NotContain(Secret);
    }

    [Test]
    public async Task Fetch_on_server_ignores_the_variables_says_so_and_sends_no_secret_to_the_server()
    {
        using var http = new FakeHttp(_ => Json(HttpStatusCode.OK, """{"imported":1,"alreadyKnown":0,"skipped":[],"line":null,"suggestedScheme":"three-part"}"""));
        var (context, _, error) = Context(http, (FeedImport.UsernameVariable, "ci"), (FeedImport.PasswordVariable, Secret));
        var (quiet, _, quietError) = Context(http);

        var code = await ImportCommand.RunAsync(context, new ImportOptions(new ServerOptions(Server), "npm:https://npm.example.test/", "semver/x", FetchOnServer: true), CancellationToken.None);
        var quietCode = await ImportCommand.RunAsync(quiet, new ImportOptions(new ServerOptions(Server), "npm:https://npm.example.test/", "semver/x", FetchOnServer: true), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        error.ToString().Should().Contain("vnr: VERSIONEER_FEED_USERNAME and VERSIONEER_FEED_PASSWORD are ignored with --fetch-on-server: the server reads the feed with its own credentials (vnr feed-credentials set).").And.NotContain(Secret);
        quietCode.Should().Be(0, quietError.ToString());
        quietError.ToString().Should().NotContain("ignored");
        http.Requests.Should().HaveCount(2).And.OnlyContain(x => x.Uri.Host == "versioneer.test" && x.Authorization == null && !x.Body!.Contains(Secret, StringComparison.Ordinal));
    }

    [Test]
    public async Task List_prints_each_credential_without_secrets()
    {
        using var http = new FakeHttp(_ => Json(HttpStatusCode.OK, """
            [
              {"id":7,"prefix":"https://pkgs.example.test/acme/","scheme":"basic","username":"ci","createdAt":"2026-12-01T10:00:00Z","updatedAt":"2026-12-02T10:00:00Z","lastUsedAt":"2026-12-03T11:30:00Z"},
              {"id":3,"prefix":"https://npm.example.test/","scheme":"bearer","username":null,"createdAt":"2026-12-01T10:00:00Z","updatedAt":"2026-12-01T10:00:00Z","lastUsedAt":null}
            ]
            """));
        using var empty = new FakeHttp(_ => Json(HttpStatusCode.OK, "[]"));
        var (context, output, error) = Context(http);
        var (emptyContext, emptyOutput, emptyError) = Context(empty);

        var code = await FeedCredentialCommands.ListAsync(context, new ServerOptions(Server), CancellationToken.None);
        var emptyCode = await FeedCredentialCommands.ListAsync(emptyContext, new ServerOptions(Server), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        http.Requests.Should().ContainSingle().Which.Should().Match<Request>(x => x.Method == HttpMethod.Get && x.Uri == new Uri("https://versioneer.test/v1/feed-credentials") && x.Body == null);
        output.ToString().Should().Be(Lines("3  https://npm.example.test/  bearer  -  never used", "7  https://pkgs.example.test/acme/  basic  ci  last used 2026-12-03T11:30:00Z"));
        emptyCode.Should().Be(0);
        emptyOutput.ToString().Should().BeEmpty();
        emptyError.ToString().Should().Contain("The server has no feed credentials.");
    }

    [Test]
    public async Task Set_sends_the_secret_from_the_environment_and_prints_the_item_without_it()
    {
        using var http = new FakeHttp(_ => Json(HttpStatusCode.OK, """{"id":7,"prefix":"https://pkgs.example.test/acme/","scheme":"basic","username":"ci","createdAt":"2026-12-01T10:00:00Z","updatedAt":"2026-12-01T10:00:00Z","lastUsedAt":null}"""));
        var (context, output, error) = Context(http, (FeedCredentialCommands.SecretVariable, Secret));

        var code = await FeedCredentialCommands.SetAsync(context, new FeedCredentialOptions(new ServerOptions(Server), "https://pkgs.example.test/acme", "Basic", "ci"), CancellationToken.None);

        code.Should().Be(0, error.ToString());
        var request = http.Requests.Should().ContainSingle().Which;
        request.Method.Should().Be(HttpMethod.Put);
        request.Uri.Should().Be(new Uri("https://versioneer.test/v1/feed-credentials"));
        request.Body.Should().Be($$"""{"prefix":"https://pkgs.example.test/acme/","scheme":"basic","username":"ci","secret":"{{Secret}}"}""");
        output.ToString().Should().Be(Lines("7  https://pkgs.example.test/acme/  basic  ci  never used"));
        error.ToString().Should().Contain("Set the basic credential for https://pkgs.example.test/acme/.");
        (output.ToString() + error.ToString()).Should().NotContain(Secret);
    }

    [Test]
    public async Task Set_reads_the_secret_file_trimmed_when_the_variable_is_not_set()
    {
        using var http = new FakeHttp(_ => Json(HttpStatusCode.OK, """{"id":2,"prefix":"https://cargo.example.test/","scheme":"token","username":null,"createdAt":"2026-12-01T10:00:00Z","updatedAt":"2026-12-01T10:00:00Z","lastUsedAt":null}"""));
        var (context, output, error) = Context(http);
        var file = Path.Combine(context.WorkingDirectory, $"secret-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(file, $"  {Secret}\r\n");
        try
        {
            var code = await FeedCredentialCommands.SetAsync(context, new FeedCredentialOptions(new ServerOptions(Server), "https://cargo.example.test", "token", SecretFile: Path.GetFileName(file)), CancellationToken.None);

            code.Should().Be(0, error.ToString());
            http.Requests.Should().ContainSingle().Which.Body.Should().Be($$"""{"prefix":"https://cargo.example.test/","scheme":"token","secret":"{{Secret}}"}""");
            (output.ToString() + error.ToString()).Should().NotContain(Secret);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Test]
    public async Task Set_needs_a_secret_a_valid_prefix_and_a_user_name_for_basic_only()
    {
        using var http = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var (context, _, _) = Context(http);
        var (withSecret, _, _) = Context(http, (FeedCredentialCommands.SecretVariable, Secret));
        var (withLineBreak, _, _) = Context(http, (FeedCredentialCommands.SecretVariable, "abc\u0001def"));
        var server = new ServerOptions(Server);

        var noSecret = () => FeedCredentialCommands.SetAsync(context, new FeedCredentialOptions(server, "https://npm.example.test/", "bearer"), CancellationToken.None);
        var missingFile = () => FeedCredentialCommands.SetAsync(context, new FeedCredentialOptions(server, "https://npm.example.test/", "bearer", SecretFile: "no-such-secret.txt"), CancellationToken.None);
        var userInfo = () => FeedCredentialCommands.SetAsync(withSecret, new FeedCredentialOptions(server, $"https://ci:{Secret}@npm.example.test/", "bearer"), CancellationToken.None);
        var query = () => FeedCredentialCommands.SetAsync(withSecret, new FeedCredentialOptions(server, $"https://npm.example.test/?token={Secret}", "bearer"), CancellationToken.None);
        var notUrl = () => FeedCredentialCommands.SetAsync(withSecret, new FeedCredentialOptions(server, "ftp://npm.example.test/", "bearer"), CancellationToken.None);
        var scheme = () => FeedCredentialCommands.SetAsync(withSecret, new FeedCredentialOptions(server, "https://npm.example.test/", "digest"), CancellationToken.None);
        var basicWithoutUser = () => FeedCredentialCommands.SetAsync(withSecret, new FeedCredentialOptions(server, "https://npm.example.test/", "basic"), CancellationToken.None);
        var bearerWithUser = () => FeedCredentialCommands.SetAsync(withSecret, new FeedCredentialOptions(server, "https://npm.example.test/", "bearer", "ci"), CancellationToken.None);
        var control = () => FeedCredentialCommands.SetAsync(withLineBreak, new FeedCredentialOptions(server, "https://npm.example.test/", "bearer"), CancellationToken.None);

        await noSecret.Should().ThrowAsync<FormatException>().WithMessage("No secret: set VERSIONEER_FEED_SECRET or give --secret-file <path>*");
        await missingFile.Should().ThrowAsync<FormatException>().WithMessage("The secret file 'no-such-secret.txt' doesn't exist.");
        (await userInfo.Should().ThrowAsync<FormatException>()).Which.Message.Should().StartWith("--prefix can't have user info").And.NotContain(Secret);
        (await query.Should().ThrowAsync<FormatException>()).Which.Message.Should().StartWith("--prefix can't have user info, a query").And.NotContain(Secret);
        await notUrl.Should().ThrowAsync<FormatException>().WithMessage("--prefix needs an absolute http(s) URL*");
        await scheme.Should().ThrowAsync<FormatException>().WithMessage("--scheme 'digest' isn't one of basic, bearer, token*");
        await basicWithoutUser.Should().ThrowAsync<FormatException>().WithMessage("The basic scheme needs --username*");
        await bearerWithUser.Should().ThrowAsync<FormatException>().WithMessage("--username is for the basic scheme only*");
        (await control.Should().ThrowAsync<FormatException>()).Which.Message.Should().StartWith("The secret can't be sent as a").And.Contain("VERSIONEER_FEED_SECRET").And.Contain("line break").And.NotContain("abc");
        http.Requests.Should().BeEmpty();
    }

    [Test]
    public async Task Remove_deletes_by_ID_and_explains_an_unknown_one()
    {
        using var http = new FakeHttp(request => request.RequestUri!.AbsolutePath.EndsWith("/7", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : Json(HttpStatusCode.NotFound, """{"title":"Not found","status":404,"detail":"There's no feed credential 8.","code":"FeedCredentialNotFound"}"""));
        var (context, output, error) = Context(http);

        var code = await FeedCredentialCommands.RemoveAsync(context, new ServerOptions(Server), "7", CancellationToken.None);
        var unknown = () => FeedCredentialCommands.RemoveAsync(context, new ServerOptions(Server), "8", CancellationToken.None);
        var invalid = () => FeedCredentialCommands.RemoveAsync(context, new ServerOptions(Server), "seven", CancellationToken.None);

        code.Should().Be(0, error.ToString());
        output.ToString().Should().BeEmpty();
        error.ToString().Should().Contain("Removed the feed credential 7.");
        await unknown.Should().ThrowAsync<FormatException>().WithMessage("The server has no feed credential 8; vnr feed-credentials list shows them.");
        await invalid.Should().ThrowAsync<FormatException>().WithMessage("'seven' isn't a feed credential's ID*");
        http.Requests.Select(x => (x.Method, x.Uri.AbsolutePath)).Should().Equal((HttpMethod.Delete, "/v1/feed-credentials/7"), (HttpMethod.Delete, "/v1/feed-credentials/8"));
    }

    [Test]
    public async Task A_server_without_a_credential_key_is_explained_by_every_command()
    {
        using var http = new FakeHttp(_ => Json(HttpStatusCode.BadRequest, """{"title":"Bad request","status":400,"detail":"Feed credentials aren't enabled: set Versioneer:Feeds:CredentialKey.","code":"FeedCredentialsDisabled"}"""));
        var (context, _, _) = Context(http, (FeedCredentialCommands.SecretVariable, Secret));
        var server = new ServerOptions(Server);

        var list = () => FeedCredentialCommands.ListAsync(context, server, CancellationToken.None);
        var set = () => FeedCredentialCommands.SetAsync(context, new FeedCredentialOptions(server, "https://npm.example.test/", "bearer"), CancellationToken.None);
        var remove = () => FeedCredentialCommands.RemoveAsync(context, server, "1", CancellationToken.None);

        foreach (var command in new[] { list, set, remove })
        {
            var message = (await command.Should().ThrowAsync<FormatException>()).Which.Message;
            message.Should().StartWith("https://versioneer.test/ doesn't store feed credentials: it has no Versioneer:Feeds:CredentialKey").And.Contain("The server said: Feed credentials aren't enabled").And.NotContain(Secret);
        }

        http.Requests.Select(x => x.Method).Should().Equal(HttpMethod.Get, HttpMethod.Put, HttpMethod.Delete);
    }

    [Test]
    public async Task The_body_and_its_JSON_match_the_API_and_the_body_never_prints_the_secret()
    {
        var body = new FeedCredentialBody("https://npm.example.test/", "bearer", null, Secret);
        var json = JsonSerializer.Serialize(body, ClientJsonContext.Default.FeedCredentialBody);
        var item = JsonSerializer.Deserialize(
            """{"id":9007199254740993,"prefix":"https://npm.example.test/","scheme":"bearer","username":null,"createdAt":"2026-12-01T10:00:00Z","updatedAt":"2026-12-02T10:00:00Z","lastUsedAt":"2026-12-03T10:00:00Z"}""",
            ClientJsonContext.Default.FeedCredentialResponse)!;

        json.Should().Be($$"""{"prefix":"https://npm.example.test/","scheme":"bearer","secret":"{{Secret}}"}""");
        body.ToString().Should().Be("https://npm.example.test/ (bearer)").And.NotContain(Secret);
        item.Should().Be(new FeedCredentialResponse(
            9007199254740993,
            "https://npm.example.test/",
            "bearer",
            null,
            new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc)));
        await Task.CompletedTask;
    }

    private static Func<string, string?> Variables(params (string Name, string Value)[] variables)
    {
        var values = variables.ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal);
        return name => values.GetValueOrDefault(name);
    }

    private static string Lines(params string[] lines) => string.Concat(lines.Select(x => x + System.Environment.NewLine));

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location);
        return response;
    }

    private static (CommandContext Context, StringWriter Output, StringWriter Error) Context(HttpMessageHandler handler, params (string Name, string Value)[] variables)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CommandContext
        {
            Out = output,
            Error = error,
            Environment = Variables(variables),
            WorkingDirectory = Path.GetTempPath(),
            Handler = handler,
            Delay = (_, _) => Task.CompletedTask,
        };
        return (context, output, error);
    }

    /// <summary>A request as the fake server saw it.</summary>
    private sealed record Request(HttpMethod Method, Uri Uri, string? Authorization, string? Body);

    /// <summary>Answers every request, and remembers them with their Authorization headers and bodies.</summary>
    private sealed class FakeHttp : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> answer;

        public FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> answer)
        {
            this.answer = answer;
        }

        public List<Request> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            this.Requests.Add(new Request(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            var response = this.answer(request);
            response.RequestMessage = request;
            return response;
        }
    }
}
