// --------------------------------------------------------------------------------------------------------------------
// <copyright file="VersioneerClient.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Api;

using System;
using System.Collections.Generic;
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
/// Calls the v1 API (plan §9). With a deploy key or the CI job's OIDC token it first gets an access token from
/// <c>/v1/auth/token</c>. In CI it
/// retries requests that are safe to repeat (plan §11): reads, prereleases, and stable requests that carry the run ID,
/// which the server answers with the same version again (plan §3.4).
/// </summary>
internal sealed class VersioneerClient
{
    private const int Attempts = 4;
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(30);
    private readonly HttpClient http;
    private readonly Credentials credentials;
    private readonly string? runId;
    private readonly string? gitRef;
    private readonly bool retry;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly Action<string> log;
    private readonly string workingDirectory;
    private string? accessToken;
    private bool exchangeRefused;

    /// <summary>Initializes a new instance of the <see cref="VersioneerClient"/> class.</summary>
    /// <param name="http">The HTTP client; its base address is the server.</param>
    /// <param name="credentials">The credentials.</param>
    /// <param name="runId">The CI run's ID, sent in the deploy-key assertion.</param>
    /// <param name="gitRef">The git ref, sent in the deploy-key assertion.</param>
    /// <param name="retry">Whether to retry (in CI).</param>
    /// <param name="delay">Waits between retries; replaced in tests.</param>
    /// <param name="log">Writes a warning.</param>
    /// <param name="workingDirectory">The folder to run CI agents in, for their OIDC tokens.</param>
    public VersioneerClient(
        HttpClient http,
        Credentials credentials,
        string? runId,
        string? gitRef,
        bool retry,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Action<string>? log = null,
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
        this.gitRef = gitRef;
        this.retry = retry;
        this.delay = delay ?? Task.Delay;
        this.log = log ?? (_ => { });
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

    /// <summary>Gets the next version (<c>versions:next</c>).</summary>
    /// <param name="package">The package.</param>
    /// <param name="body">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The version.</returns>
    public Task<NextVersionResponse> NextAsync(string package, NextVersionBody body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        var repeatable = !body.IsStable || this.runId != null || body.RunIdentity != null;
        return this.SendAsync(HttpMethod.Post, $"{PackagePath(package)}/versions:next", Content(body, ClientJsonContext.Default.NextVersionBody), ClientJsonContext.Default.NextVersionResponse, repeatable, cancellationToken)!;
    }

    /// <summary>Records a version the client chose (<c>versions:record</c>).</summary>
    /// <param name="package">The package.</param>
    /// <param name="body">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The recorded version.</returns>
    public Task<NextVersionResponse> RecordAsync(string package, RecordVersionBody body, CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Post, $"{PackagePath(package)}/versions:record", Content(body, ClientJsonContext.Default.RecordVersionBody), ClientJsonContext.Default.NextVersionResponse, false, cancellationToken)!;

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
        this.SendAsync(HttpMethod.Get, LeasePath(package, id), null, ClientJsonContext.Default.LeaseResponse, true, cancellationToken)!;

    /// <summary>Stores the release base on the held lease.</summary>
    /// <param name="package">The package.</param>
    /// <param name="id">The lease's ID.</param>
    /// <param name="body">The release base.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The lease.</returns>
    public Task<LeaseResponse> SetLeaseBaseAsync(string package, Guid id, LeaseBaseBody body, CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Put, $"{LeasePath(package, id)}/base", Content(body, ClientJsonContext.Default.LeaseBaseBody), ClientJsonContext.Default.LeaseResponse, true, cancellationToken)!;

    /// <summary>Renews a live lease; 410 <c>LeaseEnded</c> once it has ended.</summary>
    /// <param name="package">The package.</param>
    /// <param name="id">The lease's ID.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The lease.</returns>
    public Task<LeaseResponse> RenewLeaseAsync(string package, Guid id, CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Post, $"{LeasePath(package, id)}/renew", null, ClientJsonContext.Default.LeaseResponse, true, cancellationToken)!;

    /// <summary>Releases a lease; an ended or unknown lease is fine.</summary>
    /// <param name="package">The package.</param>
    /// <param name="id">The lease's ID.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public Task ReleaseLeaseAsync(string package, Guid id, CancellationToken cancellationToken) =>
        this.SendAsync<LeaseResponse>(HttpMethod.Delete, LeasePath(package, id), null, null, true, cancellationToken);

    /// <summary>Gets the latest version.</summary>
    /// <param name="package">The package.</param>
    /// <param name="line">The line, or <c>null</c> for the whole package.</param>
    /// <param name="prerelease">Whether prereleases count.</param>
    /// <param name="seenOnly">Whether only versions seen on a feed count.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The version, or <c>null</c>.</returns>
    public async Task<string?> LatestAsync(string package, string? line, bool prerelease, bool seenOnly, CancellationToken cancellationToken)
    {
        var query = new List<string> { $"prerelease={(prerelease ? "true" : "false")}" };
        if (line != null)
        {
            query.Add($"line={Uri.EscapeDataString(line)}");
        }

        if (seenOnly)
        {
            query.Add("status=seen");
        }

        var response = await this.SendAsync(HttpMethod.Get, $"{PackagePath(package)}/versions/latest?{string.Join('&', query)}", null, ClientJsonContext.Default.LatestResponse, true, cancellationToken).ConfigureAwait(false);
        return response?.Version;
    }

    /// <summary>Looks up one version.</summary>
    /// <param name="package">The package.</param>
    /// <param name="version">The version.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What the server knows about it.</returns>
    public Task<VersionLookup> GetVersionAsync(string package, string version, CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Get, $"{PackagePath(package)}/versions/{Uri.EscapeDataString(version)}", null, ClientJsonContext.Default.VersionLookup, true, cancellationToken)!;

    /// <summary>Lists the newest versions.</summary>
    /// <param name="package">The package.</param>
    /// <param name="size">How many.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The page.</returns>
    public Task<VersionPage> ListVersionsAsync(string package, int size, CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Get, $"{PackagePath(package)}/versions?limit={size.ToString(CultureInfo.InvariantCulture)}", null, ClientJsonContext.Default.VersionPage, true, cancellationToken)!;

    /// <summary>
    /// Lists the package's releases newest version first, with their commits (ADR 0021): allocations and imported or
    /// observed versions, one entry per version.
    /// </summary>
    /// <param name="package">The package.</param>
    /// <param name="stableOnly">Whether to leave out prereleases.</param>
    /// <param name="withCommitOnly">Whether to leave out versions without a commit.</param>
    /// <param name="limit">The most entries, 1 to 1000.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The page; <see cref="VersionPage.Next"/> is <c>null</c>.</returns>
    public Task<VersionPage> ListReleasesAsync(string package, bool stableOnly, bool withCommitOnly, int limit, CancellationToken cancellationToken)
    {
        var query = $"stable={(stableOnly ? "true" : "false")}&withCommit={(withCommitOnly ? "true" : "false")}&limit={limit.ToString(CultureInfo.InvariantCulture)}";
        return this.SendAsync(HttpMethod.Get, $"{PackagePath(package)}/versions?{query}", null, ClientJsonContext.Default.VersionPage, true, cancellationToken)!;
    }

    /// <summary>Gets a package's settings.</summary>
    /// <param name="package">The package.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The settings.</returns>
    public Task<PackageResponse> GetPackageAsync(string package, CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Get, PackagePath(package), null, ClientJsonContext.Default.PackageResponse, true, cancellationToken)!;

    /// <summary>Imports versions (<c>versions:import</c>). Imports are idempotent, so they are retried.</summary>
    /// <param name="package">The package.</param>
    /// <param name="body">The versions.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="repeatable">Whether the request may be retried in CI; not for a server fetch, which reads the whole feed again.</param>
    /// <returns>The result.</returns>
    public Task<ImportResult> ImportAsync(string package, ImportBody body, CancellationToken cancellationToken, bool repeatable = true) =>
        this.SendAsync(HttpMethod.Post, $"{PackagePath(package)}/versions:import", Content(body, ClientJsonContext.Default.ImportBody), ClientJsonContext.Default.ImportResult, repeatable, cancellationToken)!;

    /// <summary>Lists the feeds a package's versions are expected on (<c>GET …/feeds</c>, ADR 0017).</summary>
    /// <param name="package">The package.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The feeds, ordered by feed ID.</returns>
    public Task<IReadOnlyList<ExpectedFeedResponse>> ListFeedsAsync(string package, CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Get, $"{PackagePath(package)}/feeds", null, ClientJsonContext.Default.IReadOnlyListExpectedFeedResponse, true, cancellationToken)!;

    /// <summary>
    /// Replaces a package's expected feeds (<c>PUT …/feeds</c>), creating the package if needed. Needs an admin
    /// token. Setting the same list again changes nothing, so it is retried.
    /// </summary>
    /// <param name="package">The package.</param>
    /// <param name="body">The whole list; an empty list removes them all.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The feeds now stored, in their canonical form.</returns>
    public Task<IReadOnlyList<ExpectedFeedResponse>> SetFeedsAsync(string package, ExpectedFeedsBody body, CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Put, $"{PackagePath(package)}/feeds", Content(body, ClientJsonContext.Default.ExpectedFeedsBody), ClientJsonContext.Default.IReadOnlyListExpectedFeedResponse, true, cancellationToken)!;

    /// <summary>
    /// Has the server read every expected feed now (<c>POST …/feeds:sync</c>). Needs an admin token. Not retried: the
    /// server reads every feed again.
    /// </summary>
    /// <param name="package">The package.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What each feed had, and how many allocations are now seen.</returns>
    public Task<FeedSyncResponse> SyncFeedsAsync(string package, CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Post, $"{PackagePath(package)}/feeds:sync", null, ClientJsonContext.Default.FeedSyncResponse, false, cancellationToken)!;

    /// <summary>Lists the feed credentials, without their secrets (<c>GET /v1/feed-credentials</c>, ADR 0018). Needs an admin token.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The credentials.</returns>
    public Task<IReadOnlyList<FeedCredentialResponse>> ListFeedCredentialsAsync(CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Get, "v1/feed-credentials", null, ClientJsonContext.Default.IReadOnlyListFeedCredentialResponse, true, cancellationToken)!;

    /// <summary>
    /// Adds or replaces the credential for a prefix (<c>PUT /v1/feed-credentials</c>). Needs an admin token. Setting
    /// the same credential again changes nothing, so it is retried.
    /// </summary>
    /// <param name="body">The credential, with its secret.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The credential as the server lists it, without its secret.</returns>
    public Task<FeedCredentialResponse> SetFeedCredentialAsync(FeedCredentialBody body, CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Put, "v1/feed-credentials", Content(body, ClientJsonContext.Default.FeedCredentialBody), ClientJsonContext.Default.FeedCredentialResponse, true, cancellationToken)!;

    /// <summary>Removes a feed credential (<c>DELETE /v1/feed-credentials/{id}</c>). Needs an admin token.</summary>
    /// <param name="id">The credential's ID.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public Task RemoveFeedCredentialAsync(long id, CancellationToken cancellationToken) =>
        this.SendAsync<object>(HttpMethod.Delete, $"v1/feed-credentials/{id.ToString(CultureInfo.InvariantCulture)}", null, null, true, cancellationToken);

    /// <summary>Adds a deploy key.</summary>
    /// <param name="account">The account.</param>
    /// <param name="body">The key.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The key, with its ID.</returns>
    public Task<DeployKeyResponse> AddDeployKeyAsync(string account, CreateDeployKeyBody body, CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Post, $"v1/accounts/{Uri.EscapeDataString(account)}/deploy-keys", Content(body, ClientJsonContext.Default.CreateDeployKeyBody), ClientJsonContext.Default.DeployKeyResponse, false, cancellationToken)!;

    /// <summary>Lists an account's deploy keys.</summary>
    /// <param name="account">The account.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The keys.</returns>
    public Task<IReadOnlyList<DeployKeyResponse>> ListDeployKeysAsync(string account, CancellationToken cancellationToken) =>
        this.SendAsync(HttpMethod.Get, $"v1/accounts/{Uri.EscapeDataString(account)}/deploy-keys", null, ClientJsonContext.Default.IReadOnlyListDeployKeyResponse, true, cancellationToken)!;

    /// <summary>Revokes a deploy key.</summary>
    /// <param name="account">The account.</param>
    /// <param name="id">The key ID.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public Task RevokeDeployKeyAsync(string account, string id, CancellationToken cancellationToken) =>
        this.SendAsync<object>(HttpMethod.Delete, $"v1/accounts/{Uri.EscapeDataString(account)}/deploy-keys/{Uri.EscapeDataString(id)}", null, null, true, cancellationToken);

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
    public Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken) => this.GetAccessTokenAsync(false, cancellationToken);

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

        return TimeSpan.FromSeconds(Math.Pow(2, attempt - 1));
    }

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

    private async Task<string?> GetAccessTokenAsync(bool optional, CancellationToken cancellationToken)
    {
        if (this.accessToken != null || this.credentials.IsAnonymous || this.exchangeRefused)
        {
            return this.accessToken ?? this.credentials.AccessToken;
        }

        if (this.credentials.AccessToken != null)
        {
            return this.accessToken = this.credentials.AccessToken;
        }

        if (this.credentials.IdToken is { } idToken)
        {
            return await this.ExchangeAsync(idToken, optional, cancellationToken).ConfigureAwait(false);
        }

        using var key = DeployKeys.LoadPrivateKey(this.credentials.PrivateKey!);
        return await this.RequestTokenAsync(
            () => new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
                ["client_assertion"] = DeployKeys.CreateAssertion(key, this.credentials.KeyId!, this.TokenUrl.ToString(), this.runId, this.gitRef, DateTimeOffset.UtcNow),
            },
            $"the deploy key '{this.credentials.KeyId}'",
            true,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Exchanges the CI job's OIDC token (RFC 8693, plan §7.1). For a read, a refused token falls back to anonymous
    /// access with a warning, so public packages can still be read from a job no trust policy matches.
    /// </summary>
    private async Task<string?> ExchangeAsync(IdTokenSource source, bool optional, CancellationToken cancellationToken)
    {
        string subjectToken;
        try
        {
            subjectToken = await source.GetAsync(this.http, this.Audience, this.workingDirectory, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or JsonException || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new VersioneerApiException(0, "IdTokenUnavailable", $"No OIDC token from {source.Name}: {Describe(exception)}", exception);
        }

        try
        {
            return await this.RequestTokenAsync(
                () => new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:token-exchange",
                    ["subject_token"] = subjectToken,
                    ["subject_token_type"] = "urn:ietf:params:oauth:token-type:jwt",
                },
                $"the {source.Name} OIDC token",
                source.IsFresh,
                cancellationToken).ConfigureAwait(false);
        }
        catch (VersioneerApiException exception) when (optional && exception.Status is 400 or 401)
        {
            this.exchangeRefused = true;
            this.log($"vnr: warning: {exception.Message} Continuing without a token.");
            return null;
        }
    }

    private async Task<string> RequestTokenAsync(Func<Dictionary<string, string>> form, string what, bool repeatable, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var content = new FormUrlEncodedContent(form());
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

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, Func<HttpContent>? content, JsonTypeInfo<T>? responseType, bool repeatable, CancellationToken cancellationToken)
        where T : class
    {
        var token = await this.GetAccessTokenAsync(method == HttpMethod.Get, cancellationToken).ConfigureAwait(false);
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
                    token = await this.GetAccessTokenAsync(false, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (!repeatable || !this.ShouldRetry(response.StatusCode, attempt))
                {
                    var problem = await ReadAsync(response, ClientJsonContext.Default.Problem, cancellationToken).ConfigureAwait(false);
                    var code = problem?.Code ?? problem?.Title ?? response.StatusCode.ToString();
                    var detail = problem?.Detail ?? $"{(int)response.StatusCode} {response.ReasonPhrase}";
                    if (response.StatusCode == HttpStatusCode.Unauthorized && token == null && this.credentials.Hint != null)
                    {
                        detail += " " + this.credentials.Hint;
                    }

                    throw new VersioneerApiException((int)response.StatusCode, code, detail) { RetryAfter = response.Headers.RetryAfter?.Delta };
                }

                await this.delay(RetryDelay(response, attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsUnreachable(exception, cancellationToken))
            {
                if (!repeatable)
                {
                    throw Unreachable(exception);
                }

                await this.WaitOrThrowUnreachableAsync(exception, attempt, cancellationToken).ConfigureAwait(false);
            }
        }

        VersioneerApiException Unreachable(Exception exception) =>
            new(0, "Unreachable", $"{this.Server} couldn't be reached: {Describe(exception)}", exception);
    }

    private async Task WaitOrThrowUnreachableAsync(Exception exception, int attempt, CancellationToken cancellationToken)
    {
        if (!this.retry || attempt >= Attempts)
        {
            throw new VersioneerApiException(0, "Unreachable", $"{this.Server} couldn't be reached: {Describe(exception)}", exception);
        }

        await this.delay(TimeSpan.FromSeconds(Math.Pow(2, attempt - 1)), cancellationToken).ConfigureAwait(false);
    }

    private bool ShouldRetry(HttpStatusCode status, int attempt) =>
        this.retry && attempt < Attempts && (status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)status >= 500);
}
