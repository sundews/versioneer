// --------------------------------------------------------------------------------------------------------------------
// <copyright file="RecordedRegistry.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds.Development.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Answers requests from recorded registry responses (files under <c>Recorded/</c>) or bodies given in the test. A URL
/// it doesn't know answers 404, as a registry does for an unknown package. Every requested URL is kept.
/// </summary>
internal sealed class RecordedRegistry : HttpMessageHandler
{
    private readonly Dictionary<string, (HttpStatusCode Status, Func<string> Body, string ContentType)> responses = new(StringComparer.Ordinal);

    /// <summary>Gets the URLs requested, in order.</summary>
    public List<string> Requested { get; } = [];

    /// <summary>Gets the Accept headers sent, by URL.</summary>
    public Dictionary<string, string> Accept { get; } = new(StringComparer.Ordinal);

    /// <summary>Answers a URL with a recorded file.</summary>
    /// <param name="url">The absolute URL.</param>
    /// <param name="file">The file, relative to <c>Recorded/</c>.</param>
    /// <param name="contentType">The content type.</param>
    /// <returns>This registry.</returns>
    public RecordedRegistry File(string url, string file, string contentType = "application/json") =>
        this.Answer(url, HttpStatusCode.OK, () => System.IO.File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Recorded", file)), contentType);

    /// <summary>Answers a URL with a body.</summary>
    /// <param name="url">The absolute URL.</param>
    /// <param name="body">The body.</param>
    /// <param name="contentType">The content type.</param>
    /// <returns>This registry.</returns>
    public RecordedRegistry Body(string url, string body, string contentType = "application/json") => this.Answer(url, HttpStatusCode.OK, () => body, contentType);

    /// <summary>Answers a URL with a status and no body.</summary>
    /// <param name="url">The absolute URL.</param>
    /// <param name="status">The status.</param>
    /// <returns>This registry.</returns>
    public RecordedRegistry Status(string url, HttpStatusCode status) => this.Answer(url, status, () => string.Empty, "text/plain");

    /// <inheritdoc/>
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var url = request.RequestUri!.AbsoluteUri;
        this.Requested.Add(url);
        this.Accept[url] = request.Headers.Accept.ToString();
        if (!this.responses.TryGetValue(url, out var answer))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
        }

        return Task.FromResult(new HttpResponseMessage(answer.Status)
        {
            RequestMessage = request,
            Content = new StringContent(answer.Body(), Encoding.UTF8, answer.ContentType),
        });
    }

    private RecordedRegistry Answer(string url, HttpStatusCode status, Func<string> body, string contentType)
    {
        this.responses[new Uri(url).AbsoluteUri] = (status, body, contentType);
        return this;
    }
}
