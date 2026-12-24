// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersioneerClient.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Api;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.Auth;

/// <summary>
/// Calls the v1 API (plan §9). With the admin key or the CI job's OIDC token it first gets an access token from
/// <c>/v1/auth/token</c>. In CI it retries requests that are safe to repeat (plan §11): reads, renewing and releasing a
/// lease, and taking one with the run's ID, which the server answers with the same lease again.
/// </summary>
internal sealed class VersioneerClient
{
    private const int Attempts = 4;

    // For a lease the build depends on: with the pauses, 35 seconds when the server refuses at once and at most 105, less
    // than the 120 a lease lives without a renewal.
    private const int LeaseAttempts = 7;
    private static readonly TimeSpan MaxPause = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(30);
    private readonly HttpClient http;
    private readonly Credentials credentials;
    private readonly string? runId;
    private readonly bool retry;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly string workingDirectory;
    private string? accessToken;

    /// <summary>Initializes a new instance of the <see cref="VersioneerClient"/> class.</summary>
    /// <param name="http">The HTTP client; its base address is the server.</param>
    /// <param name="credentials">The credentials.</param>
    /// <param name="runId">The CI run's ID, or <c>null</c>: with it, taking a lease is safe to repeat.</param>
    /// <param name="retry">Whether to retry (in CI).</param>
    /// <param name="delay">Waits between retries; replaced in tests.</param>
    /// <param name="workingDirectory">The folder to run CI agents in, for their OIDC tokens.</param>
    public VersioneerClient(
        HttpClient http,
        Credentials credentials,
        string? runId,
        bool retry,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        string? workingDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (http.BaseAddress == null)
        {
            throw new ArgumentException("The HTTP client needs the server as its base address.", nameof(http));
        }

        this.http = http;
        this.credentials = credentials;
        this.runId = runId;
        this.retry = retry;
        this.delay = delay ?? Task.Delay;
        this.workingDirectory = workingDirectory ?? Environment.CurrentDirectory;
    }

    /// <summary>Gets the server.</summary>
    public Uri Server => this.http.BaseAddress!;

    /// <summary>Gets when the access token the server issued expires, or <c>null</c> when it issued none or didn't say.</summary>
    public DateTimeOffset? AccessTokenExpiresAt { get; private set; }

    /// <summary>Gets the token endpoint, the audience of client assertions.</summary>
    public Uri TokenUrl => new(this.Server, "v1/auth/token");

    /// <summary>Gets the audience OIDC tokens are requested for: the server's URL without the trailing slash.</summary>
    public string Audience => this.Server.ToString().TrimEnd('/');

    /// <summary>Splits <c>ecosystem/name</c>.</summary>
    /// <param name="package">The package.</param>
    /// <returns>The ecosystem and the name.</returns>
    /// <exception cref="FormatException">It has no ecosystem.</exception>
    public static (string Ecosystem, string Name) ParsePackage(string package)
    {
        ArgumentNullException.ThrowIfNull(package);
        var slash = package.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash == package.Length - 1)
        {
            throw new FormatException($"'{package}' isn't a package. Write it as ecosystem/name, e.g. nuget/Sundew.Base.");
        }

        return (package[..slash], package[(slash + 1)..]);
    }

    /// <summary>
    /// Waits until the server and its database answer. Both may sleep while nobody uses them, and then take a minute or
    /// more to start, longer than the retries of a request last.
    /// </summary>
    /// <param name="patience">How long to wait.</param>
    /// <param name="log">Says that it waits, once.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    /// <exception cref="VersioneerApiException">The server didn't answer in time.</exception>
    public async Task WaitUntilAwakeAsync(TimeSpan patience, Action<string> log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(log);
        var waited = TimeSpan.Zero;
        for (var attempt = 1; ; attempt++)
        {
            var started = Stopwatch.GetTimestamp();
            string problem;
            Exception? cause = null;
            try
            {
                using var response = await this.http.GetAsync(new Uri("health/ready", UriKind.Relative), cancellationToken).ConfigureAwait(false);
                if ((int)response.StatusCode < 500)
                {
                    return;
                }

                problem = $"{(int)response.StatusCode} {response.ReasonPhrase}";
            }
            catch (Exception exception) when (IsUnreachable(exception, cancellationToken))
            {
                problem = Describe(exception);
                cause = exception;
            }

            var pause = Pause(attempt);
            waited += Stopwatch.GetElapsedTime(started) + pause;
            if (waited > patience)
            {
                throw new VersioneerApiException(0, "Unreachable", $"{this.Server} didn't answer within {patience.TotalMinutes:0.#} minutes: {problem}", cause);
            }

            if (attempt == 1)
            {
                log($"{this.Server} doesn't answer yet ({problem}). It may be starting: waiting for up to {patience.TotalMinutes:0.#} minutes.");
            }

            await this.delay(pause, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Takes the package's lease (ADR 0022): joins its waiting line.</summary>
    /// <param name="package">The package.</param>
    /// <param name="body">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The lease.</returns>
    public Task<LeaseResponse> TakeLeaseAsync(string package, LeaseBody body, CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Post, $"{PackagePath(package)}/leases", Content(body, ClientJsonContext.Default.LeaseBody), ClientJsonContext.Default.LeaseResponse, this.runId != null, cancellationToken)!;

    /// <summary>Gets a lease; polling keeps it in line or alive.</summary>
    /// <param name="package">The package.</param>
    /// <param name="id">The lease's ID.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The lease.</returns>
    public Task<LeaseResponse> PollLeaseAsync(string package, Guid id, CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Get, LeasePath(package, id), null, ClientJsonContext.Default.LeaseResponse, true, cancellationToken, LeaseAttempts)!;

    /// <summary>Renews a live lease; 410 <c>LeaseEnded</c> once it has ended.</summary>
    /// <param name="package">The package.</param>
    /// <param name="id">The lease's ID.</param>
    /// <param name="patient">Whether to outlast a restart of the server; the keeper has retries of its own.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The lease.</returns>
    public Task<LeaseResponse> RenewLeaseAsync(string package, Guid id, bool patient, CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Post, $"{LeasePath(package, id)}/renew", null, ClientJsonContext.Default.LeaseResponse, true, cancellationToken, patient ? LeaseAttempts : Attempts)!;

    /// <summary>Releases a lease; an ended or unknown lease is fine.</summary>
    /// <param name="package">The package.</param>
    /// <param name="id">The lease's ID.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public Task ReleaseLeaseAsync(string package, Guid id, CancellationToken cancellationToken) =>
        this.SendAsync<LeaseResponse>(HttpMethod.Delete, LeasePath(package, id), null, null, true, cancellationToken);

    /// <summary>Creates an account. Needs an admin token.</summary>
    /// <param name="body">The account to create.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The account.</returns>
    public Task<AccountResponse> CreateAccountAsync(CreateAccountBody body, CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Post, "v1/accounts", Content(body, ClientJsonContext.Default.CreateAccountBody), ClientJsonContext.Default.AccountResponse, false, cancellationToken)!;

    /// <summary>Lists the accounts. Needs an admin token.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The accounts.</returns>
    public Task<IReadOnlyList<AccountResponse>> ListAccountsAsync(CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Get, "v1/accounts", null, ClientJsonContext.Default.IReadOnlyListAccountResponse, true, cancellationToken)!;

    /// <summary>Gets the trusted OIDC issuers (<c>GET /v1/oidc/issuers</c>).</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The issuers.</returns>
    public Task<IReadOnlyList<OidcIssuerResponse>> ListIssuersAsync(CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Get, "v1/oidc/issuers", null, ClientJsonContext.Default.IReadOnlyListOidcIssuerResponse, true, cancellationToken)!;

    /// <summary>Lists an account's trust policies.</summary>
    /// <param name="account">The account.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The policies.</returns>
    public Task<IReadOnlyList<TrustPolicyResponse>> ListTrustPoliciesAsync(string account, CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Get, $"v1/accounts/{Uri.EscapeDataString(account)}/trust-policies", null, ClientJsonContext.Default.IReadOnlyListTrustPolicyResponse, true, cancellationToken)!;

    /// <summary>Sets the trust policies of a pattern. Needs an admin token.</summary>
    /// <param name="account">The account.</param>
    /// <param name="body">The policies.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The pattern's policies afterwards.</returns>
    public Task<IReadOnlyList<TrustPolicyResponse>> ApplyTrustPoliciesAsync(string account, ApplyTrustBody body, CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Put, $"v1/accounts/{Uri.EscapeDataString(account)}/trust-policies", Content(body, ClientJsonContext.Default.ApplyTrustBody), ClientJsonContext.Default.IReadOnlyListTrustPolicyResponse, true, cancellationToken)!;

    /// <summary>Deletes a trust policy. Needs an admin token.</summary>
    /// <param name="account">The account.</param>
    /// <param name="name">The policy's name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public Task DeleteTrustPolicyAsync(string account, string name, CancellationToken cancellationToken) =>
        this.SendAsync<object>(HttpMethod.Delete, $"v1/accounts/{Uri.EscapeDataString(account)}/trust-policies/{Uri.EscapeDataString(name)}", null, null, true, cancellationToken);

    /// <summary>Gets an access token for the credentials.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The token, or <c>null</c> for anonymous access.</returns>
    public async Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (this.accessToken != null || this.credentials.IsAnonymous)
        {
            return this.accessToken;
        }

        if (this.credentials.AccessToken != null)
        {
            return this.accessToken = this.credentials.AccessToken;
        }

        if (this.credentials.IdToken is { } idToken)
        {
            return await this.ExchangeAsync(idToken, cancellationToken).ConfigureAwait(false);
        }

        using var key = KeyPairs.LoadPrivateKey(this.credentials.PrivateKey!);
        return await this.RequestTokenAsync(
            () => Task.FromResult(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
                ["client_assertion"] = KeyPairs.CreateAssertion(key, this.credentials.KeyId!, this.TokenUrl.ToString(), DateTimeOffset.UtcNow, this.http.Timeout),
            }),
            $"the key '{this.credentials.KeyId}'",
            true,
            cancellationToken).ConfigureAwait(false);
    }

    private static string PackagePath(string package)
    {
        var (ecosystem, name) = ParsePackage(package);
        return $"v1/packages/{Uri.EscapeDataString(ecosystem)}/{Uri.EscapeDataString(name)}";
    }

    private static string LeasePath(string package, Guid id) => $"{PackagePath(package)}/leases/{id.ToString("D", CultureInfo.InvariantCulture)}";

    private static Func<HttpContent> Content<T>(T body, JsonTypeInfo<T> typeInfo) =>
        () => JsonContent.Create(body, typeInfo);

    private static bool IsUnreachable(Exception exception, CancellationToken cancellationToken) =>
        exception is HttpRequestException || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested);

    private static TimeSpan RetryDelay(HttpResponseMessage response, int attempt)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta)
        {
            return delta < MaxRetryAfter ? delta : MaxRetryAfter;
        }

        return Pause(attempt);
    }

    private static TimeSpan Pause(int attempt) => TimeSpan.FromSeconds(Math.Min(MaxPause.TotalSeconds, Math.Pow(2, attempt - 1)));

    private static string Describe(Exception exception)
    {
        var builder = new StringBuilder(exception is TaskCanceledException ? "the request timed out" : exception.Message);
        for (var inner = exception.InnerException; inner != null && exception is not TaskCanceledException; inner = inner.InnerException)
        {
            builder.Append(" (").Append(inner.Message).Append(')');
        }

        return builder.ToString();
    }

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync(typeInfo, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Exchanges the CI job's OIDC token (RFC 8693, plan §7.1).</summary>
    private async Task<string> ExchangeAsync(IdTokenSource source, CancellationToken cancellationToken)
    {
        // A new token for each attempt: the server accepts one only once, also when its answer got lost.
        return await this.RequestTokenAsync(
            async () => new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:token-exchange",
                ["subject_token"] = await SubjectTokenAsync().ConfigureAwait(false),
                ["subject_token_type"] = "urn:ietf:params:oauth:token-type:jwt",
            },
            $"the {source.Name} OIDC token",
            source.IsFresh,
            cancellationToken).ConfigureAwait(false);

        async Task<string> SubjectTokenAsync()
        {
            try
            {
                return await source.GetAsync(this.http, this.Audience, this.workingDirectory, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or JsonException || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                throw new VersioneerApiException(0, "IdTokenUnavailable", $"No OIDC token from {source.Name}: {Describe(exception)}", exception);
            }
        }
    }

    private async Task<string> RequestTokenAsync(Func<Task<Dictionary<string, string>>> form, string what, bool repeatable, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var content = new FormUrlEncodedContent(await form().ConfigureAwait(false));
            try
            {
                using var response = await this.http.PostAsync(new Uri("v1/auth/token", UriKind.Relative), content, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var token = await response.Content.ReadFromJsonAsync(ClientJsonContext.Default.TokenResponse, cancellationToken).ConfigureAwait(false);
                    this.AccessTokenExpiresAt = token!.ExpiresIn > 0 ? DateTimeOffset.UtcNow.AddSeconds(token.ExpiresIn) : null;
                    return this.accessToken = token.AccessToken;
                }

                if (!repeatable || !this.ShouldRetry(response.StatusCode, attempt))
                {
                    var error = await ReadAsync(response, ClientJsonContext.Default.TokenError, cancellationToken).ConfigureAwait(false);
                    throw new VersioneerApiException((int)response.StatusCode, error?.Error ?? "TokenError", $"The server refused {what}: {error?.ErrorDescription ?? response.ReasonPhrase}");
                }

                await this.delay(RetryDelay(response, attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsUnreachable(exception, cancellationToken))
            {
                if (!repeatable)
                {
                    throw new VersioneerApiException(0, "Unreachable", $"{this.Server} couldn't be reached: {Describe(exception)}", exception);
                }

                await this.WaitOrThrowUnreachableAsync(exception, attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, Func<HttpContent>? content, JsonTypeInfo<T>? responseType, bool repeatable, CancellationToken cancellationToken, int attempts = Attempts)
        where T : class
    {
        var token = await this.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        var refreshed = false;
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (content != null)
            {
                request.Content = content();
            }

            if (token != null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            try
            {
                using var response = await this.http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return responseType == null || response.StatusCode == HttpStatusCode.NoContent
                        ? null
                        : await response.Content.ReadFromJsonAsync(responseType, cancellationToken).ConfigureAwait(false);
                }

                // An expired access token of a fresh OIDC token source is exchanged again once (a lease keeper outlives it).
                if (response.StatusCode == HttpStatusCode.Unauthorized && token != null && !refreshed && this.credentials.IdToken is { IsFresh: true })
                {
                    refreshed = true;
                    this.accessToken = null;
                    token = await this.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (!repeatable || !this.ShouldRetry(response.StatusCode, attempt, attempts))
                {
                    var problem = await ReadAsync(response, ClientJsonContext.Default.Problem, cancellationToken).ConfigureAwait(false);
                    var code = problem?.Code ?? problem?.Title ?? response.StatusCode.ToString();
                    var detail = problem?.Detail ?? $"{(int)response.StatusCode} {response.ReasonPhrase}";
                    if (response.StatusCode == HttpStatusCode.Unauthorized && token == null && this.credentials.Hint != null)
                    {
                        detail += " " + this.credentials.Hint;
                    }

                    throw new VersioneerApiException((int)response.StatusCode, code, detail);
                }

                await this.delay(RetryDelay(response, attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsUnreachable(exception, cancellationToken))
            {
                if (!repeatable)
                {
                    throw Unreachable(exception);
                }

                await this.WaitOrThrowUnreachableAsync(exception, attempt, cancellationToken, attempts).ConfigureAwait(false);
            }
        }

        VersioneerApiException Unreachable(Exception exception) =>
            new(0, "Unreachable", $"{this.Server} couldn't be reached: {Describe(exception)}", exception);
    }

    private async Task WaitOrThrowUnreachableAsync(Exception exception, int attempt, CancellationToken cancellationToken, int attempts = Attempts)
    {
        if (!this.retry || attempt >= attempts)
        {
            throw new VersioneerApiException(0, "Unreachable", $"{this.Server} couldn't be reached: {Describe(exception)}", exception);
        }

        await this.delay(Pause(attempt), cancellationToken).ConfigureAwait(false);
    }

    private bool ShouldRetry(HttpStatusCode status, int attempt, int attempts = Attempts) =>
        this.retry && attempt < attempts && (status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)status >= 500);
}
