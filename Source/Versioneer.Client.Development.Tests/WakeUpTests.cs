// --------------------------------------------------------------------------------------------------------------------
// <copyright file="WakeUpTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Development.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Client.Api;
using Versioneer.Client.Auth;

/// <summary>A server that sleeps while nobody uses it: <c>vnr prepare</c> waits for it in CI.</summary>
public sealed class WakeUpTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(4);

    [Test]
    public async Task A_server_that_answers_is_asked_once()
    {
        var (calls, delays, logs) = await RunAsync(_ => new HttpResponseMessage(HttpStatusCode.OK));

        calls.Should().Be(1);
        delays.Should().BeEmpty();
        logs.Should().BeEmpty();
    }

    [Test]
    public async Task An_older_server_without_the_health_check_counts_as_awake() =>
        (await RunAsync(_ => new HttpResponseMessage(HttpStatusCode.NotFound))).Calls.Should().Be(1);

    [Test]
    public async Task A_sleeping_server_is_waited_for_until_its_database_answers_too()
    {
        var (calls, delays, logs) = await RunAsync(x => x switch
        {
            1 => throw new HttpRequestException("Connection refused"),
            2 or 3 => throw new TaskCanceledException(),
            < 8 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => new HttpResponseMessage(HttpStatusCode.OK),
        });

        calls.Should().Be(8);
        delays.Should().Equal(1, 2, 4, 8, 10, 10, 10);
        logs.Should().ContainSingle().Which.Should().Be("https://versioneer.test/ doesn't answer yet (Connection refused). It may be starting: waiting for up to 4 minutes.");
    }

    [Test]
    public async Task Patience_ends()
    {
        var act = () => RunAsync(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        (await act.Should().ThrowAsync<VersioneerApiException>()).WithMessage("*https://versioneer.test/ didn't answer within 4 minutes: 503 *");
    }

    [Test]
    public async Task Ctrl_C_ends_the_wait_at_once()
    {
        using var cancellation = new CancellationTokenSource();
        var act = () => RunAsync(
            _ =>
            {
                cancellation.Cancel();
                throw new TaskCanceledException();
            },
            cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Test]
    public async Task A_retried_token_exchange_sends_a_new_token()
    {
        // The server accepts a token once. It may have counted this one before its database went away.
        var issued = 0;
        var exchanged = new List<string>();
        using var handler = new Handler(null, async request =>
        {
            if (request.RequestUri!.Host == "ci.test")
            {
                return Json($$"""{"value":"token-{{++issued}}"}""");
            }

            var form = await request.Content!.ReadAsStringAsync();
            exchanged.Add(form.Split('&').Single(x => x.StartsWith("subject_token=", StringComparison.Ordinal)));
            return exchanged.Count < 3 ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : Json("""{"access_token":"access","expires_in":900}""");
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://versioneer.test/") };
        var credentials = new Credentials(null, null, null, new IdTokenSource(IdTokenKind.GitHub, null, "https://ci.test/token?v=1", "t", null));
        var client = new VersioneerClient(http, credentials, "1", true, (_, _) => Task.CompletedTask);

        var token = await client.GetAccessTokenAsync(CancellationToken.None);

        token.Should().Be("access");
        exchanged.Should().Equal("subject_token=token-1", "subject_token=token-2", "subject_token=token-3");
    }

    [Test]
    [Arguments(true, 7, 35)]
    [Arguments(false, 4, 7)]
    public async Task A_lease_a_build_depends_on_outlasts_a_restart_of_the_server(bool patient, int calls, int seconds)
    {
        var delays = new List<double>();
        var requests = 0;
        using var handler = new Handler(null, _ =>
        {
            requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://versioneer.test/") };
        var client = new VersioneerClient(http, new Credentials(null, null, null), "1", true, (x, _) =>
        {
            delays.Add(x.TotalSeconds);
            return Task.CompletedTask;
        });

        var renew = () => client.RenewLeaseAsync("nuget/Acme.Tool", Guid.NewGuid(), patient, CancellationToken.None);

        await renew.Should().ThrowAsync<VersioneerApiException>();
        requests.Should().Be(calls);
        delays.Sum().Should().Be(seconds);
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static async Task<(int Calls, List<double> Delays, List<string> Logs)> RunAsync(Func<int, HttpResponseMessage> answer, CancellationToken cancellationToken = default)
    {
        var delays = new List<double>();
        var logs = new List<string>();
        using var handler = new Handler(answer);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://versioneer.test/") };
        var client = new VersioneerClient(http, new Credentials(null, null, null), "1", true, (x, _) =>
        {
            delays.Add(x.TotalSeconds);
            return Task.CompletedTask;
        });
        await client.WaitUntilAwakeAsync(Patience, logs.Add, cancellationToken);
        return (handler.Calls, delays, logs);
    }

    private sealed class Handler(Func<int, HttpResponseMessage>? answer, Func<HttpRequestMessage, Task<HttpResponseMessage>>? respond = null) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (respond != null)
            {
                return respond(request);
            }

            request.RequestUri!.AbsolutePath.Should().Be("/health/ready");
            return Task.FromResult(answer!(++this.Calls));
        }
    }
}
