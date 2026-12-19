// --------------------------------------------------------------------------------------------------------------------
// <copyright file="HealthCheck.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server;

using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// <c>versioneer --health-check [path or URL]</c>: asks a running server on this machine whether it is ready, for the
/// container's <c>HEALTHCHECK</c>. The default is <c>/health/ready</c> on the first port of <c>ASPNETCORE_HTTP_PORTS</c>
/// (8080 in the image).
/// </summary>
public static class HealthCheck
{
    /// <summary>Checks the server.</summary>
    /// <param name="target">A path such as <c>/health/live</c>, a URL, or <c>null</c> for <c>/health/ready</c>.</param>
    /// <param name="error">Where to write why it failed.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>0 when healthy, 1 otherwise.</returns>
    public static async Task<int> RunAsync(string? target, TextWriter error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(error);
        var url = Url(target, Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS"));
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        try
        {
            using var response = await http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return 0;
            }

            error.WriteLine($"{url}: {(int)response.StatusCode} {response.ReasonPhrase}");
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            error.WriteLine($"{url}: {exception.Message}");
        }

        return 1;
    }

    /// <summary>Gets the URL to check.</summary>
    /// <param name="target">A path, a URL, or <c>null</c>.</param>
    /// <param name="ports">The value of <c>ASPNETCORE_HTTP_PORTS</c>, or <c>null</c>.</param>
    /// <returns>The URL.</returns>
    public static Uri Url(string? target, string? ports)
    {
        if (Uri.TryCreate(target, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https")
        {
            return absolute;
        }

        var port = ports?.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "8080";
        return new Uri($"http://127.0.0.1:{port}{(string.IsNullOrEmpty(target) ? "/health/ready" : target)}");
    }
}
