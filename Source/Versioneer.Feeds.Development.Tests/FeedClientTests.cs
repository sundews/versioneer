// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedClientTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds.Development.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Feeds.Http;

/// <summary>The fetch guard: the policy, redirects, size limits, status mapping and the address check when connecting (ADR 0016).</summary>
public sealed class FeedClientTests
{
    private const string UserAgent = "versioneer-tests/1.0";

    [Test]
    [Arguments("https://api.nuget.org/v3/index.json", true)]
    [Arguments("https://API.NuGet.org/v3/index.json", true)]
    [Arguments("https://api.nuget.org./v3/index.json", true)]
    [Arguments("https://registry.npmjs.org/left-pad", true)]
    [Arguments("https://pkgs.example.com/feed", true)]
    [Arguments("https://a.b.example.com/feed", true)]
    [Arguments("https://example.com/feed", false)]
    [Arguments("https://evilexample.com/feed", false)]
    [Arguments("https://example.com.evil.org/feed", false)]
    [Arguments("https://nuget.org/v3/index.json", false)]
    [Arguments("https://api.nuget.org.evil.org/v3/index.json", false)]
    [Arguments("https://index.crates.io/1/a", false)]
    public void The_allow_list_matches_hosts_exactly_or_as_subdomains_of_a_wildcard(string url, bool expected)
    {
        var policy = Policy(["api.nuget.org", "Registry.npmjs.org", "*.example.com"]);

        policy.IsAllowed(new Uri(url), out var reason).Should().Be(expected, reason);
        if (!expected)
        {
            reason.Should().Contain("isn't on the allow-list");
        }
    }

    [Test]
    public void Without_an_allow_list_any_https_host_is_allowed()
    {
        var policy = Policy(null);

        policy.IsAllowed(new Uri("https://anything.example.org/x"), out _).Should().BeTrue();
        policy.IsAllowedHost("whatever").Should().BeTrue();
    }

    [Test]
    [Arguments("https://localhost/x", false, true)]
    [Arguments("http://localhost:8080/x", true, true)]
    [Arguments("http://LOCALHOST:8080/x", true, true)]
    [Arguments("http://127.0.0.1:8080/x", true, true)]
    [Arguments("http://127.4.5.6/x", true, true)]
    [Arguments("http://[::1]:8080/x", true, true)]
    [Arguments("http://localhost:8080/x", false, false)]
    [Arguments("http://127.0.0.1:8080/x", false, false)]
    [Arguments("http://[::1]:8080/x", false, false)]
    [Arguments("http://10.0.0.1/x", true, false)]
    [Arguments("http://registry.internal/x", true, false)]
    [Arguments("http://api.nuget.org/v3/index.json", true, false)]
    [Arguments("ftp://api.nuget.org/x", true, false)]
    [Arguments("file:///etc/passwd", true, false)]
    public void Only_https_is_fetched_and_http_only_from_loopback_with_private_addresses_allowed(string url, bool allowPrivateAddresses, bool expected)
    {
        var policy = Policy(null, allowPrivateAddresses);

        policy.IsAllowed(new Uri(url), out var reason).Should().Be(expected, reason);
        if (!expected)
        {
            reason.Should().NotBeNullOrWhiteSpace();
        }
    }

    [Test]
    public void Loopback_http_must_still_be_on_the_allow_list()
    {
        Policy(["api.nuget.org"], true).IsAllowed(new Uri("http://localhost:5000/x"), out var reason).Should().BeFalse();
        reason.Should().Contain("allow-list");
        Policy(["localhost"], true).IsAllowed(new Uri("http://localhost:5000/x"), out _).Should().BeTrue();
        Policy(["127.0.0.1"], true).IsAllowed(new Uri("http://127.0.0.1:5000/x"), out _).Should().BeTrue();
        Policy(["[::1]"], true).IsAllowed(new Uri("http://[::1]:5000/x"), out _).Should().BeTrue();
    }

    [Test]
    public void Relative_urls_are_not_allowed()
    {
        Policy(null).IsAllowed(new Uri("/v3/index.json", UriKind.Relative), out var reason).Should().BeFalse();
        reason.Should().Contain("absolute");
    }

    [Test]
    public void The_permissive_policy_allows_any_host_over_https_or_http()
    {
        var policy = FeedFetchPolicy.Permissive(UserAgent);

        policy.IsAllowed(new Uri("https://nexus.corp.example/repository/npm/"), out _).Should().BeTrue();
        policy.IsAllowed(new Uri("http://localhost:4873/"), out _).Should().BeTrue();
        policy.IsAllowed(new Uri("http://nexus.corp.example:8081/repository/npm/"), out _).Should().BeTrue();
        policy.IsAllowed(new Uri("ftp://nexus.corp.example/"), out _).Should().BeFalse();
        policy.FollowRedirects.Should().BeTrue();
        policy.AllowHttp.Should().BeTrue();
    }

    [Test]
    public async Task A_body_that_does_not_decompress_is_an_invalid_response()
    {
        using var client = new FeedClient(FeedFetchPolicy.Permissive(UserAgent), new CorruptGzipHandler());

        var exception = await Fails(() => client.GetAsync(new Uri("https://api.nuget.org/v3/index.json"), null, CancellationToken.None));

        exception.Error.Should().Be(FeedError.InvalidResponse);
        exception.Message.Should().Contain("can't be decoded");
    }

    [Test]
    public async Task A_url_that_is_not_allowed_is_refused_before_it_is_requested()
    {
        var handler = new ScriptedHandler();
        using var client = new FeedClient(Policy(["api.nuget.org"]), handler);

        var exception = await Fails(() => client.GetAsync(new Uri("https://evil.example.org/x"), null, CancellationToken.None));

        exception.Error.Should().Be(FeedError.NotAllowed);
        exception.Message.Should().Contain("https://evil.example.org/x").And.Contain("allow-list");
        handler.Requested.Should().BeEmpty();
    }

    [Test]
    public async Task A_plain_http_url_is_refused_before_it_is_requested()
    {
        var handler = new ScriptedHandler();
        using var client = new FeedClient(Policy(null, true), handler);

        var exception = await Fails(() => client.GetAsync(new Uri("http://api.nuget.org/v3/index.json"), null, CancellationToken.None));

        exception.Error.Should().Be(FeedError.NotAllowed);
        exception.Message.Should().Contain("http://api.nuget.org/v3/index.json").And.Contain("https");
        handler.Requested.Should().BeEmpty();
    }

    [Test]
    [Arguments(HttpStatusCode.MovedPermanently)]
    [Arguments(HttpStatusCode.Found)]
    [Arguments(HttpStatusCode.SeeOther)]
    [Arguments(HttpStatusCode.TemporaryRedirect)]
    [Arguments(HttpStatusCode.PermanentRedirect)]
    public async Task Redirects_are_followed(HttpStatusCode status)
    {
        var handler = new ScriptedHandler()
            .Redirect("https://a.example.com/old", status, "https://b.example.com/new")
            .Body("https://b.example.com/new", "{\"ok\":true}");
        using var client = new FeedClient(Policy(["*.example.com"]), handler);

        var response = await client.GetAsync(new Uri("https://a.example.com/old"), "application/json", CancellationToken.None);

        response.NotFound.Should().BeFalse();
        response.Uri.AbsoluteUri.Should().Be("https://b.example.com/new");
        response.Body.Should().Be("{\"ok\":true}");
        handler.Requested.Should().Equal("https://a.example.com/old", "https://b.example.com/new");
        handler.Accept.Should().AllBe("application/json");
    }

    [Test]
    public async Task Relative_redirects_are_resolved_against_the_url_that_redirected()
    {
        var handler = new ScriptedHandler()
            .Redirect("https://a.example.com/v3/index.json", HttpStatusCode.Found, "/v3-flat/index.json")
            .Redirect("https://a.example.com/v3-flat/index.json", HttpStatusCode.TemporaryRedirect, "other.json?x=1")
            .Body("https://a.example.com/v3-flat/other.json?x=1", "{}");
        using var client = new FeedClient(Policy(["a.example.com"]), handler);

        var response = await client.GetAsync(new Uri("https://a.example.com/v3/index.json"), null, CancellationToken.None);

        response.Uri.AbsoluteUri.Should().Be("https://a.example.com/v3-flat/other.json?x=1");
        response.Body.Should().Be("{}");
    }

    [Test]
    public async Task A_redirect_off_the_allow_list_is_refused()
    {
        var handler = new ScriptedHandler()
            .Redirect("https://api.nuget.org/v3/index.json", HttpStatusCode.Found, "https://evil.example.org/index.json")
            .Body("https://evil.example.org/index.json", "{}");
        using var client = new FeedClient(Policy(["api.nuget.org"]), handler);

        var exception = await Fails(() => client.GetAsync(new Uri("https://api.nuget.org/v3/index.json"), null, CancellationToken.None));

        exception.Error.Should().Be(FeedError.NotAllowed);
        exception.Message.Should().Contain("https://evil.example.org/index.json");
        handler.Requested.Should().Equal("https://api.nuget.org/v3/index.json");
    }

    [Test]
    public async Task A_redirect_to_plain_http_is_refused()
    {
        var handler = new ScriptedHandler()
            .Redirect("https://api.nuget.org/v3/index.json", HttpStatusCode.MovedPermanently, "http://api.nuget.org/v3/index.json");
        using var client = new FeedClient(Policy(["api.nuget.org"]), handler);

        var exception = await Fails(() => client.GetAsync(new Uri("https://api.nuget.org/v3/index.json"), null, CancellationToken.None));

        exception.Error.Should().Be(FeedError.NotAllowed);
        handler.Requested.Should().HaveCount(1);
    }

    [Test]
    public async Task At_most_five_redirects_are_followed()
    {
        var handler = new ScriptedHandler(request =>
        {
            var hop = int.Parse(request.RequestUri!.Segments[^1], System.Globalization.CultureInfo.InvariantCulture);
            var response = new HttpResponseMessage(HttpStatusCode.Found) { RequestMessage = request };
            response.Headers.Location = new Uri((hop + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), UriKind.Relative);
            return response;
        });
        using var client = new FeedClient(Policy(["a.example.com"]), handler);

        var exception = await Fails(() => client.GetAsync(new Uri("https://a.example.com/hop/0"), null, CancellationToken.None));

        exception.Error.Should().Be(FeedError.InvalidResponse);
        exception.Message.Should().Contain("more than 5");
        handler.Requested.Should().Equal(Enumerable.Range(0, FeedFetchPolicy.MaxRedirects + 1).Select(x => $"https://a.example.com/hop/{x}"));
    }

    [Test]
    public async Task Five_redirects_are_fine()
    {
        var handler = new ScriptedHandler(request =>
        {
            var hop = int.Parse(request.RequestUri!.Segments[^1], System.Globalization.CultureInfo.InvariantCulture);
            if (hop == FeedFetchPolicy.MaxRedirects)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent("done") };
            }

            var response = new HttpResponseMessage(HttpStatusCode.MovedPermanently) { RequestMessage = request };
            response.Headers.Location = new Uri($"https://a.example.com/hop/{hop + 1}");
            return response;
        });
        using var client = new FeedClient(Policy(["a.example.com"]), handler);

        var response = await client.GetAsync(new Uri("https://a.example.com/hop/0"), null, CancellationToken.None);

        response.Body.Should().Be("done");
        response.Uri.AbsoluteUri.Should().Be("https://a.example.com/hop/5");
    }

    [Test]
    public async Task Redirects_are_not_followed_when_the_policy_says_so()
    {
        var handler = new ScriptedHandler()
            .Redirect("https://a.example.com/old", HttpStatusCode.Found, "https://a.example.com/new")
            .Body("https://a.example.com/new", "{}");
        using var client = new FeedClient(Policy(["a.example.com"]) with { FollowRedirects = false }, handler);

        var exception = await Fails(() => client.GetAsync(new Uri("https://a.example.com/old"), null, CancellationToken.None));

        exception.Error.Should().Be(FeedError.InvalidResponse);
        exception.Message.Should().Contain("https://a.example.com/new").And.Contain("redirects aren't followed");
        handler.Requested.Should().Equal("https://a.example.com/old");
    }

    [Test]
    public async Task A_handler_that_followed_a_redirect_itself_is_checked_too()
    {
        var handler = new ScriptedHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://evil.example.org/x"),
            Content = new StringContent("{}"),
        });
        using var client = new FeedClient(Policy(["api.nuget.org"]), handler);

        var exception = await Fails(() => client.GetAsync(new Uri("https://api.nuget.org/x"), null, CancellationToken.None));

        exception.Error.Should().Be(FeedError.NotAllowed);
        exception.Message.Should().Contain("https://evil.example.org/x");
    }

    [Test]
    public async Task A_body_with_a_length_over_the_limit_is_too_large()
    {
        var handler = new ScriptedHandler().Body("https://a.example.com/big", new string('x', 1001));
        using var client = new FeedClient(Policy(["a.example.com"], maxResponseBytes: 1000), handler);

        var exception = await Fails(() => client.GetAsync(new Uri("https://a.example.com/big"), null, CancellationToken.None));

        exception.Error.Should().Be(FeedError.TooLarge);
        exception.Message.Should().Contain("1001 bytes").And.Contain("1000 bytes");
    }

    [Test]
    public async Task A_body_without_a_length_is_cut_off_at_the_limit()
    {
        var handler = new ScriptedHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new UnknownLengthContent(Encoding.UTF8.GetBytes(new string('x', 250_000))),
        });
        using var client = new FeedClient(Policy(["a.example.com"], maxResponseBytes: 100_000), handler);

        var exception = await Fails(() => client.GetAsync(new Uri("https://a.example.com/big"), null, CancellationToken.None));

        exception.Error.Should().Be(FeedError.TooLarge);
        exception.Message.Should().Contain("more than the limit of 100000 bytes");
    }

    [Test]
    public async Task A_body_at_the_limit_is_read()
    {
        var body = new string('x', 1000);
        var handler = new ScriptedHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new UnknownLengthContent(Encoding.UTF8.GetBytes(body)),
        });
        using var client = new FeedClient(Policy(["a.example.com"], maxResponseBytes: 1000), handler);

        var response = await client.GetAsync(new Uri("https://a.example.com/x"), null, CancellationToken.None);

        response.Body.Should().Be(body);
    }

    [Test]
    public async Task Bodies_are_decoded_by_their_charset_and_byte_order_mark()
    {
        var handler = new ScriptedHandler()
            .Body("https://a.example.com/utf8", "{\"name\":\"Søren\"}")
            .Respond("https://a.example.com/bom", request => new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent([.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("{\"name\":\"Æble\"}")]),
            })
            .Respond("https://a.example.com/latin1", request => new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(Encoding.Latin1.GetBytes("Ål")) { Headers = { { "Content-Type", "text/plain; charset=iso-8859-1" } } },
            });
        using var client = new FeedClient(Policy(["a.example.com"]), handler);

        (await client.GetAsync(new Uri("https://a.example.com/utf8"), null, CancellationToken.None)).Body.Should().Be("{\"name\":\"Søren\"}");
        (await client.GetAsync(new Uri("https://a.example.com/bom"), null, CancellationToken.None)).Body.Should().Be("{\"name\":\"Æble\"}");
        (await client.GetAsync(new Uri("https://a.example.com/latin1"), null, CancellationToken.None)).Body.Should().Be("Ål");
    }

    [Test]
    [Arguments(HttpStatusCode.NotFound)]
    [Arguments(HttpStatusCode.Gone)]
    public async Task Not_found_and_gone_are_not_found(HttpStatusCode status)
    {
        var registry = new RecordedRegistry().Status("https://a.example.com/x", status);
        using var client = new FeedClient(Policy(["a.example.com"]), registry);

        var response = await client.GetAsync(new Uri("https://a.example.com/x"), null, CancellationToken.None);

        response.NotFound.Should().BeTrue();
        response.Body.Should().BeEmpty();
        response.Uri.AbsoluteUri.Should().Be("https://a.example.com/x");
    }

    [Test]
    [Arguments(HttpStatusCode.Unauthorized, FeedError.Unauthorized)]
    [Arguments(HttpStatusCode.Forbidden, FeedError.Unauthorized)]
    [Arguments(HttpStatusCode.TooManyRequests, FeedError.Unreachable)]
    [Arguments(HttpStatusCode.InternalServerError, FeedError.Unreachable)]
    [Arguments(HttpStatusCode.BadGateway, FeedError.Unreachable)]
    [Arguments(HttpStatusCode.ServiceUnavailable, FeedError.Unreachable)]
    [Arguments(HttpStatusCode.BadRequest, FeedError.InvalidResponse)]
    [Arguments(HttpStatusCode.NotAcceptable, FeedError.InvalidResponse)]
    [Arguments(HttpStatusCode.NotModified, FeedError.InvalidResponse)]
    [Arguments(HttpStatusCode.Found, FeedError.InvalidResponse)]
    public async Task Errors_are_mapped_by_status(HttpStatusCode status, FeedError expected)
    {
        var registry = new RecordedRegistry().Status("https://a.example.com/x", status);
        using var client = new FeedClient(Policy(["a.example.com"]), registry);

        var exception = await Fails(() => client.GetAsync(new Uri("https://a.example.com/x"), null, CancellationToken.None));

        exception.Error.Should().Be(expected);
        exception.Message.Should().Contain("https://a.example.com/x").And.Contain(((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Test]
    public async Task Network_errors_are_unreachable()
    {
        var handler = new ScriptedHandler(_ => throw new HttpRequestException("No such host is known."));
        using var client = new FeedClient(Policy(["a.example.com"]), handler);

        var exception = await Fails(() => client.GetAsync(new Uri("https://a.example.com/x"), null, CancellationToken.None));

        exception.Error.Should().Be(FeedError.Unreachable);
        exception.Message.Should().Contain("can't be reached");
    }

    [Test]
    public async Task A_refused_address_surfacing_through_the_handler_is_not_allowed()
    {
        var handler = new ScriptedHandler(_ => throw new HttpRequestException(
            HttpRequestError.ConnectionError,
            "Connection failed.",
            new FeedException(FeedError.NotAllowed, "a.example.com resolves to 10.0.0.1, which isn't public, and private addresses aren't allowed.")));
        using var client = new FeedClient(Policy(["a.example.com"]), handler);

        var exception = await Fails(() => client.GetAsync(new Uri("https://a.example.com/x"), null, CancellationToken.None));

        exception.Error.Should().Be(FeedError.NotAllowed);
        exception.Message.Should().Contain("https://a.example.com/x").And.Contain("10.0.0.1");
    }

    [Test]
    public async Task A_timeout_is_unreachable()
    {
        var handler = new ScriptedHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("Not reached.");
        });
        using var client = new FeedClient(Policy(["a.example.com"]) with { Timeout = TimeSpan.FromMilliseconds(100) }, handler);

        var exception = await Fails(() => client.GetAsync(new Uri("https://a.example.com/x"), null, CancellationToken.None));

        exception.Error.Should().Be(FeedError.Unreachable);
        exception.Message.Should().Contain("didn't answer within 0.1 seconds");
    }

    [Test]
    public async Task Cancellation_by_the_caller_is_not_a_feed_error()
    {
        var handler = new ScriptedHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("Not reached.");
        });
        using var client = new FeedClient(Policy(["a.example.com"]), handler);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var act = () => client.GetAsync(new Uri("https://a.example.com/x"), null, cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Test]
    public async Task The_user_agent_and_accept_header_are_sent()
    {
        var handler = new ScriptedHandler().Body("https://a.example.com/x", "{}");
        using var client = new FeedClient(Policy(["a.example.com"]), handler);

        await client.GetAsync(new Uri("https://a.example.com/x"), "application/vnd.npm.install-v1+json", CancellationToken.None);

        handler.UserAgents.Should().Equal(UserAgent);
        handler.Accept.Should().Equal("application/vnd.npm.install-v1+json");
    }

    [Test]
    public async Task A_loopback_address_is_refused_when_connecting_even_when_the_host_is_allowed()
    {
        await using var server = LoopbackServer.Start(_ => LoopbackServer.Ok("{}"));
        var url = new Uri($"https://127.0.0.1:{server.Port}/v3/index.json");
        var policy = Policy(["127.0.0.1"], allowPrivateAddresses: false);
        policy.IsAllowed(url, out _).Should().BeTrue();
        using var client = new FeedClient(policy);

        var exception = await Fails(() => client.GetAsync(url, null, CancellationToken.None));

        exception.Error.Should().Be(FeedError.NotAllowed);
        exception.Message.Should().Contain(url.AbsoluteUri).And.Contain("127.0.0.1").And.Contain("isn't public");
        server.Connections.Should().Be(0);
    }

    [Test]
    public async Task A_host_that_resolves_to_loopback_is_refused_when_connecting()
    {
        await using var server = LoopbackServer.Start(_ => LoopbackServer.Ok("{}"));
        var url = new Uri($"https://localhost:{server.Port}/v3/index.json");
        var policy = Policy(["localhost"], allowPrivateAddresses: false);
        policy.IsAllowed(url, out _).Should().BeTrue();
        using var client = new FeedClient(policy);

        var exception = await Fails(() => client.GetAsync(url, null, CancellationToken.None));

        exception.Error.Should().Be(FeedError.NotAllowed);
        exception.Message.Should().Contain("localhost resolves to").And.Contain("private addresses aren't allowed");
        server.Connections.Should().Be(0);
    }

    [Test]
    public async Task A_loopback_registry_is_read_when_private_addresses_are_allowed()
    {
        await using var server = LoopbackServer.Start(request => request.StartsWith("GET /v3/index.json ", StringComparison.Ordinal)
            ? LoopbackServer.Ok("{\"version\":\"3.0.0\"}")
            : LoopbackServer.Status(404));
        var url = new Uri($"http://127.0.0.1:{server.Port}/v3/index.json");
        using var client = new FeedClient(Policy(["127.0.0.1"], allowPrivateAddresses: true));

        var response = await client.GetAsync(url, "application/json", CancellationToken.None);
        var missing = await client.GetAsync(new Uri($"http://127.0.0.1:{server.Port}/nothing"), null, CancellationToken.None);

        response.NotFound.Should().BeFalse();
        response.Body.Should().Be("{\"version\":\"3.0.0\"}");
        missing.NotFound.Should().BeTrue();
        server.Connections.Should().BeGreaterThan(0);
        server.Requests.Should().Contain(x => x.Contains("User-Agent: " + UserAgent, StringComparison.OrdinalIgnoreCase));
    }

    [Test]
    public async Task A_redirect_to_a_loopback_registry_is_followed_when_private_addresses_are_allowed()
    {
        await using var server = LoopbackServer.Start(request => request.StartsWith("GET /old ", StringComparison.Ordinal)
            ? LoopbackServer.Redirect("/new")
            : LoopbackServer.Ok("moved"));
        using var client = new FeedClient(Policy(["127.0.0.1"], allowPrivateAddresses: true));

        var response = await client.GetAsync(new Uri($"http://127.0.0.1:{server.Port}/old"), null, CancellationToken.None);

        response.Body.Should().Be("moved");
        response.Uri.AbsolutePath.Should().Be("/new");
    }

    [Test]
    public async Task A_chunked_body_over_the_limit_is_cut_off_on_a_real_connection()
    {
        await using var server = LoopbackServer.Start(_ => LoopbackServer.Chunked(new string('x', 4096), 64));
        using var client = new FeedClient(Policy(["127.0.0.1"], allowPrivateAddresses: true, maxResponseBytes: 100_000));

        var exception = await Fails(() => client.GetAsync(new Uri($"http://127.0.0.1:{server.Port}/big"), null, CancellationToken.None));

        exception.Error.Should().Be(FeedError.TooLarge);
    }

    [Test]
    public async Task A_chunked_body_under_the_limit_is_read_on_a_real_connection()
    {
        await using var server = LoopbackServer.Start(_ => LoopbackServer.Chunked("ab", 3));
        using var client = new FeedClient(Policy(["127.0.0.1"], allowPrivateAddresses: true, maxResponseBytes: 100_000));

        var response = await client.GetAsync(new Uri($"http://127.0.0.1:{server.Port}/small"), null, CancellationToken.None);

        response.Body.Should().Be("ababab");
    }

    private static FeedFetchPolicy Policy(IReadOnlyList<string>? allowedHosts, bool allowPrivateAddresses = false, long maxResponseBytes = 1024 * 1024) =>
        new(allowedHosts, allowPrivateAddresses, TimeSpan.FromSeconds(10), maxResponseBytes, UserAgent);

    private static async Task<FeedException> Fails(Func<Task> act)
    {
        try
        {
            await act();
        }
        catch (FeedException exception)
        {
            return exception;
        }

        throw new InvalidOperationException("Expected a FeedException.");
    }

    /// <summary>Answers requests from a script, keeping what was requested.</summary>
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> responses = new(StringComparer.Ordinal);
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? fallback;

        public ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage>? fallback = null)
        {
            this.fallback = fallback == null ? null : (request, _) => Task.FromResult(fallback(request));
        }

        public ScriptedHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fallback)
        {
            this.fallback = fallback;
        }

        public List<string> Requested { get; } = [];

        public List<string> Accept { get; } = [];

        public List<string> UserAgents { get; } = [];

        public ScriptedHandler Respond(string url, Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            this.responses[new Uri(url).AbsoluteUri] = respond;
            return this;
        }

        public ScriptedHandler Body(string url, string body) =>
            this.Respond(url, request => new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(body, Encoding.UTF8, "application/json") });

        public ScriptedHandler Redirect(string url, HttpStatusCode status, string location) =>
            this.Respond(url, request =>
            {
                var response = new HttpResponseMessage(status) { RequestMessage = request };
                response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
                return response;
            });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            this.Requested.Add(url);
            this.Accept.Add(request.Headers.Accept.ToString());
            this.UserAgents.Add(request.Headers.UserAgent.ToString());
            if (this.responses.TryGetValue(url, out var respond))
            {
                return Task.FromResult(respond(request));
            }

            return this.fallback != null
                ? this.fallback(request, cancellationToken)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
        }
    }

    /// <summary>A body whose length isn't known up front, like a chunked one.</summary>
    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes, 0, bytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>A minimal HTTP/1.1 responder on a loopback port, one request per connection.</summary>
    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly Func<string, byte[]> respond;
        private readonly CancellationTokenSource stopping = new();
        private readonly List<string> requests = [];
        private readonly Lock gate = new();
        private Task? loop;
        private int connections;

        private LoopbackServer(Func<string, byte[]> respond)
        {
            this.respond = respond;
            this.listener = new TcpListener(IPAddress.Loopback, 0);
        }

        public int Port => ((IPEndPoint)this.listener.LocalEndpoint).Port;

        public int Connections => Volatile.Read(ref this.connections);

        public IReadOnlyList<string> Requests
        {
            get
            {
                lock (this.gate)
                {
                    return [.. this.requests];
                }
            }
        }

        public static LoopbackServer Start(Func<string, byte[]> respond)
        {
            var server = new LoopbackServer(respond);
            server.listener.Start();
            server.loop = server.AcceptAsync();
            return server;
        }

        public static byte[] Ok(string body)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            return [.. Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"), .. bytes];
        }

        public static byte[] Status(int status) => Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Status\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

        public static byte[] Redirect(string location) => Encoding.ASCII.GetBytes($"HTTP/1.1 302 Found\r\nLocation: {location}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

        public static byte[] Chunked(string chunk, int count)
        {
            var response = new StringBuilder("HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n");
            for (var i = 0; i < count; i++)
            {
                response.Append(chunk.Length.ToString("X", System.Globalization.CultureInfo.InvariantCulture)).Append("\r\n").Append(chunk).Append("\r\n");
            }

            return Encoding.ASCII.GetBytes(response.Append("0\r\n\r\n").ToString());
        }

        public async ValueTask DisposeAsync()
        {
            await this.stopping.CancelAsync();
            this.listener.Stop();
            try
            {
                if (this.loop != null)
                {
                    await this.loop;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }

            this.stopping.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!this.stopping.IsCancellationRequested)
            {
                var client = await this.listener.AcceptTcpClientAsync(this.stopping.Token);
                Interlocked.Increment(ref this.connections);
                _ = this.ServeAsync(client);
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[8192];
                    var request = new StringBuilder();
                    while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await stream.ReadAsync(buffer, this.stopping.Token);
                        if (read == 0)
                        {
                            return;
                        }

                        request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }

                    var text = request.ToString();
                    lock (this.gate)
                    {
                        this.requests.Add(text);
                    }

                    await stream.WriteAsync(this.respond(text), this.stopping.Token);
                    await stream.FlushAsync(this.stopping.Token);
                }
                catch (IOException)
                {
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
    }

    /// <summary>Answers with a body that claims to be gzip but isn't, as a decompressing handler would see it.</summary>
    private sealed class CorruptGzipHandler : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var gzip = new System.IO.Compression.GZipStream(new System.IO.MemoryStream("not gzip at all"u8.ToArray()), System.IO.Compression.CompressionMode.Decompress);
            return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StreamContent(gzip), RequestMessage = request });
        }
    }
}
