// --------------------------------------------------------------------------------------------------------------------
// <copyright file="FeedClient.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Feeds.Http;

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Does every HTTP request of the feed sources, under a <see cref="FeedFetchPolicy"/> (ADR 0016): each URL, the
/// first and every redirect, is checked before it's requested; the addresses a host resolves to are checked when
/// connecting; redirects are followed by hand; and bodies are read up to the size limit. Answers 404 and 410 as not
/// found; throws <see cref="FeedException"/> for everything else that isn't a success.
/// </summary>
public sealed class FeedClient : IDisposable
{
    private const int ReadChunkSize = 81920;

    private readonly HttpClient http;
    private readonly IFeedCredentials? credentials;

    /// <summary>Initializes a new instance of the <see cref="FeedClient"/> class.</summary>
    /// <param name="policy">What may be fetched.</param>
    /// <param name="handler">The HTTP handler, replaced in tests; <c>null</c> for the guarded default.</param>
    /// <param name="credentials">The credentials to send, per URL (ADR 0018), or <c>null</c> for none.</param>
    public FeedClient(FeedFetchPolicy policy, HttpMessageHandler? handler = null, IFeedCredentials? credentials = null)
    {
        this.credentials = credentials;
        ArgumentNullException.ThrowIfNull(policy);
        this.Policy = policy;
        this.http = handler == null ? new HttpClient(CreateHandler(policy), true) : new HttpClient(handler, false);

        // The timeout covers each request, body included, so it's applied per request rather than by HttpClient.
        this.http.Timeout = Timeout.InfiniteTimeSpan;
        this.http.MaxResponseContentBufferSize = Math.Clamp(policy.MaxResponseBytes, 1, int.MaxValue);
        this.http.DefaultRequestHeaders.UserAgent.ParseAdd(policy.UserAgent);
    }

    /// <summary>Gets the policy.</summary>
    public FeedFetchPolicy Policy { get; }

    /// <summary>Gets a URL, following redirects when the policy says so.</summary>
    /// <param name="uri">The URL.</param>
    /// <param name="accept">The Accept header, or <c>null</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The answer.</returns>
    /// <exception cref="FeedException">The URL isn't allowed, can't be reached, needs credentials, answered an error, or is too large.</exception>
    public async Task<FeedResponse> GetAsync(Uri uri, string? accept, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var current = uri;
        for (var redirects = 0; ; redirects++)
        {
            this.EnsureAllowed(current);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (this.Policy.Timeout > TimeSpan.Zero)
            {
                timeout.CancelAfter(this.Policy.Timeout);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            if (accept != null)
            {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
            }

            // Asked again for every hop: a redirect to another origin gets no credential, unless one covers it.
            if (this.credentials?.HeaderFor(current) is { } authorization)
            {
                request.Headers.Authorization = authorization;
            }

            try
            {
                using var response = await this.http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);

                // An injected handler may follow redirects itself; whatever answered must be allowed too.
                var answered = response.RequestMessage?.RequestUri is { IsAbsoluteUri: true } requestUri ? requestUri : current;
                if (answered != current)
                {
                    this.EnsureAllowed(answered);
                }

                if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
                {
                    var next = location.IsAbsoluteUri ? location : new Uri(answered, location);
                    if (!this.Policy.FollowRedirects)
                    {
                        throw new FeedException(FeedError.InvalidResponse, $"{answered} redirected to {next}, and redirects aren't followed.");
                    }

                    if (redirects >= FeedFetchPolicy.MaxRedirects)
                    {
                        throw new FeedException(FeedError.InvalidResponse, $"{uri} redirected more than {FeedFetchPolicy.MaxRedirects} times; the last one to {next}.");
                    }

                    current = next;
                    continue;
                }

                // 451 is how sparse indexes (and Cargo) say a crate isn't available, like 404 and 410.
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.UnavailableForLegalReasons)
                {
                    return new FeedResponse(answered, true, string.Empty);
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new FeedException(
                        response.StatusCode switch
                        {
                            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => FeedError.Unauthorized,
                            HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError => FeedError.Unreachable,
                            _ => FeedError.InvalidResponse,
                        },
                        $"{answered} answered {(int)response.StatusCode} {response.ReasonPhrase}.");
                }

                return new FeedResponse(answered, false, await ReadBodyAsync(response, answered, this.Policy.MaxResponseBytes, timeout.Token).ConfigureAwait(false));
            }
            catch (HttpRequestException exception) when (NotAllowedCause(exception) is { } cause)
            {
                throw new FeedException(FeedError.NotAllowed, $"{current} isn't allowed: {cause.Message}", exception);
            }
            catch (HttpRequestException exception)
            {
                throw new FeedException(FeedError.Unreachable, $"{current} can't be reached: {exception.Message}", exception);
            }
            catch (IOException exception)
            {
                throw new FeedException(FeedError.Unreachable, $"{current} can't be read: {exception.Message}", exception);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new FeedException(FeedError.Unreachable, $"{current} didn't answer within {this.Policy.Timeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} seconds.", exception);
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose() => this.http.Dispose();

    private static SocketsHttpHandler CreateHandler(FeedFetchPolicy policy)
    {
        var allowPrivateAddresses = policy.AllowPrivateAddresses;
        var allowHttp = policy.AllowHttp;
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),

            // A proxy would resolve the host itself, past the address check; with private addresses allowed there is no
            // address check to bypass, so vnr keeps the system proxy.
            UseProxy = allowPrivateAddresses,
            ConnectCallback = (context, cancellationToken) => ConnectAsync(context, allowPrivateAddresses, allowHttp, cancellationToken),
        };
    }

    /// <summary>Reads a body, refusing it once it's larger than the policy allows, whether or not it has a length.</summary>
    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, Uri uri, long max, CancellationToken cancellationToken)
    {
        var length = response.Content.Headers.ContentLength;
        if (length > max)
        {
            throw TooLarge(uri, max, length);
        }

        try
        {
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                using var body = new MemoryStream(length is { } known ? (int)Math.Min(known, int.MaxValue) : 0);
                var chunk = new byte[ReadChunkSize];
                long total = 0;
                int read;
                while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > max)
                    {
                        throw TooLarge(uri, max, null);
                    }

                    body.Write(chunk, 0, read);
                }

                body.Position = 0;
                using var reader = new StreamReader(body, EncodingOf(response.Content), detectEncodingFromByteOrderMarks: true);
                return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException or DecoderFallbackException)
        {
            // A body that doesn't decompress (gzip, deflate: InvalidDataException; brotli: InvalidOperationException),
            // or names a character set that doesn't exist.
            throw new FeedException(FeedError.InvalidResponse, $"{uri} answered a body that can't be decoded: {exception.Message}", exception);
        }
    }

    private static FeedException TooLarge(Uri uri, long max, long? size)
    {
        var limit = max.ToString(CultureInfo.InvariantCulture);
        var message = size is { } bytes
            ? $"{uri} answered {bytes.ToString(CultureInfo.InvariantCulture)} bytes, more than the limit of {limit} bytes."
            : $"{uri} answered more than the limit of {limit} bytes.";
        return new FeedException(FeedError.TooLarge, message);
    }

    /// <summary>
    /// Resolves the host and connects to the first address that may be connected to: any, when private addresses are
    /// allowed, else only public ones (<see cref="NetworkAddresses.IsPublic"/>); for http, only loopback ones. The check
    /// is on the address connected to, so DNS rebinding can't slip past it.
    /// </summary>
    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, bool allowPrivateAddresses, bool allowHttp, CancellationToken cancellationToken)
    {
        var host = NetworkAddresses.NormalizeHost(context.DnsEndPoint.Host);
        IPAddress[] addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        var http = !allowHttp && context.InitialRequestMessage.RequestUri?.Scheme == Uri.UriSchemeHttp;
        var allowed = addresses
            .Select(x => x.IsIPv4MappedToIPv6 ? x.MapToIPv4() : x)
            .Where(x => http ? NetworkAddresses.IsLoopback(x) : allowPrivateAddresses || NetworkAddresses.IsPublic(x))
            .Distinct()
            .ToArray();
        if (allowed.Length == 0)
        {
            var resolved = addresses.Length == 0 ? "no address" : string.Join(", ", addresses.Select(x => x.ToString()));
            var why = http
                ? $"{host} resolves to {resolved}; http is only fetched from loopback addresses."
                : $"{host} resolves to {resolved}, which isn't public, and private addresses aren't allowed.";
            throw new FeedException(FeedError.NotAllowed, why);
        }

        ExceptionDispatchInfo? lastError = null;
        foreach (var address in allowed)
        {
            Socket? socket = null;
            try
            {
                socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
                var stream = new NetworkStream(socket, ownsSocket: true);
                socket = null;
                return stream;
            }
            catch (SocketException exception)
            {
                lastError = ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                socket?.Dispose();
            }
        }

        lastError!.Throw();
        throw new UnreachableException();
    }

    private static FeedException? NotAllowedCause(Exception exception)
    {
        for (var inner = exception.InnerException; inner != null; inner = inner.InnerException)
        {
            if (inner is FeedException { Error: FeedError.NotAllowed } feedException)
            {
                return feedException;
            }
        }

        return null;
    }

    private static bool IsRedirect(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static Encoding EncodingOf(HttpContent content)
    {
        var charset = content.Headers.ContentType?.CharSet?.Trim('"', '\'', ' ');
        if (!string.IsNullOrEmpty(charset))
        {
            try
            {
                return Encoding.GetEncoding(charset);
            }
            catch (ArgumentException)
            {
                // An encoding the runtime doesn't know is read as UTF-8, like JSON is.
            }
        }

        return Encoding.UTF8;
    }

    private void EnsureAllowed(Uri uri)
    {
        if (!this.Policy.IsAllowed(uri, out var reason))
        {
            throw new FeedException(FeedError.NotAllowed, $"{uri} isn't allowed: {reason}.");
        }
    }
}
