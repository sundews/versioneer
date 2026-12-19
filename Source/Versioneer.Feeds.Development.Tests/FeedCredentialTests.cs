// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedCredentialTests.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds.Development.Tests;

using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using Versioneer.Feeds.Http;

/// <summary>Feed credentials (ADR 0018): which URLs they cover and how they are sent.</summary>
public sealed class FeedCredentialTests
{
    [Test]
    [Arguments("https://pkgs.example.com/acme/", "https://pkgs.example.com/acme/npm/registry/pkg", true)]
    [Arguments("https://pkgs.example.com/acme", "https://pkgs.example.com/acme/index.json", true)]
    [Arguments("https://pkgs.example.com/acme", "https://pkgs.example.com/acme", true)]
    [Arguments("https://pkgs.example.com/acme/", "https://pkgs.example.com/acme-other/index.json", false)]
    [Arguments("https://pkgs.example.com/acme/", "http://pkgs.example.com/acme/index.json", false)]
    [Arguments("https://pkgs.example.com/acme/", "https://pkgs.example.com:8443/acme/index.json", false)]
    [Arguments("https://pkgs.example.com/acme/", "https://evil.example.com/acme/index.json", false)]
    [Arguments("https://PKGS.example.com/", "https://pkgs.example.com/x", true)]
    public void A_credential_covers_its_origin_and_path(string prefix, string url, bool expected) =>
        new FeedCredential(new Uri(prefix), FeedCredential.Bearer, null, "t").Covers(new Uri(url)).Should().Be(expected);

    [Test]
    public void Headers_follow_the_scheme_and_the_longest_prefix_wins()
    {
        var basic = new FeedCredential(new Uri("https://pkgs.example.com/"), FeedCredential.Basic, "ci", "s3cret");
        var bearer = new FeedCredential(new Uri("https://pkgs.example.com/npm/"), FeedCredential.Bearer, null, "npm-token");
        var token = new FeedCredential(new Uri("https://cargo.example.com/index/"), FeedCredential.Token, null, "cargo-token");
        var credentials = FeedCredential.Of([basic, bearer, token]);

        credentials.HeaderFor(new Uri("https://pkgs.example.com/nuget/v3/index.json"))!.ToString().Should().Be("Basic " + Convert.ToBase64String("ci:s3cret"u8.ToArray()));
        credentials.HeaderFor(new Uri("https://pkgs.example.com/npm/left-pad"))!.ToString().Should().Be("Bearer npm-token");
        credentials.HeaderFor(new Uri("https://cargo.example.com/index/se/rd/serde"))!.ToString().Should().Be("cargo-token");
        credentials.HeaderFor(new Uri("https://other.example.com/")).Should().BeNull();
        basic.ToString().Should().NotContain("s3cret");
    }

    [Test]
    [Arguments("basic", "pässword with spaces", true)]
    [Arguments("bearer", "abc.DEF-123_~+/=", true)]
    [Arguments("bearer", "has space", true)]
    [Arguments("bearer", "nön-ascii", false)]
    [Arguments("token", "has space", false)]
    [Arguments("token", "abc123", true)]
    [Arguments("basic", "line\nbreak", false)]
    [Arguments("basic", "", false)]
    public void Secrets_must_be_sendable_with_their_scheme(string scheme, string secret, bool expected)
    {
        FeedCredential.IsSendable(scheme, secret, out var reason).Should().Be(expected);
        if (!expected && secret.Length > 0)
        {
            reason.Should().NotContain(secret);
        }
    }

    [Test]
    public async Task The_client_sends_a_credential_only_where_it_covers_and_not_after_a_redirect_elsewhere()
    {
        var handler = new Recorder();
        var credentials = FeedCredential.Of([new FeedCredential(new Uri("https://pkgs.example.com/"), FeedCredential.Bearer, null, "t")]);
        using var client = new FeedClient(FeedFetchPolicy.Permissive("test"), handler, credentials);

        await client.GetAsync(new Uri("https://pkgs.example.com/start"), null, CancellationToken.None);

        handler.Seen.Should().Equal("https://pkgs.example.com/start Bearer t", "https://cdn.example.net/blob (none)");
    }

    private sealed class Recorder : HttpMessageHandler
    {
        public System.Collections.Generic.List<string> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Seen.Add($"{request.RequestUri} {request.Headers.Authorization?.ToString() ?? "(none)"}");
            var response = request.RequestUri!.Host == "pkgs.example.com"
                ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://cdn.example.net/blob") } }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
