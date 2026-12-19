// --------------------------------------------------------------------------------------------------------------------
// <copyright file="IdTokenSource.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Auth;

using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.Runs;

/// <summary>
/// Gets the CI job's OIDC token for trusted publishing (plan §7.1), which <c>vnr</c> exchanges for an access token.
/// Detected from the CI system's environment; <c>VERSIONEER_ID_TOKEN</c> holds a token from anywhere else.
/// </summary>
/// <param name="Kind">Where the token comes from.</param>
/// <param name="Value">The token, for <see cref="IdTokenKind.Variable"/>.</param>
/// <param name="RequestUrl">GitHub's <c>ACTIONS_ID_TOKEN_REQUEST_URL</c>.</param>
/// <param name="RequestToken">GitHub's <c>ACTIONS_ID_TOKEN_REQUEST_TOKEN</c>.</param>
/// <param name="Audience">The audience from <c>VERSIONEER_AUDIENCE</c>, or <c>null</c> for the server's URL.</param>
internal sealed record IdTokenSource(IdTokenKind Kind, string? Value, string? RequestUrl, string? RequestToken, string? Audience)
{
    /// <summary>The environment variable holding an OIDC token.</summary>
    public const string Variable = "VERSIONEER_ID_TOKEN";

    /// <summary>The environment variable holding the audience to request tokens for.</summary>
    public const string AudienceVariable = "VERSIONEER_AUDIENCE";

    /// <summary>Gets a name for messages.</summary>
    public string Name => this.Kind switch
    {
        IdTokenKind.Variable => Variable,
        IdTokenKind.GitHub => "GitHub Actions",
        IdTokenKind.Buildkite => "Buildkite",
        _ => "CircleCI",
    };

    /// <summary>Gets a value indicating whether each request gets a new token, so a failed exchange can be retried.</summary>
    public bool IsFresh => this.Kind != IdTokenKind.Variable;

    /// <summary>Detects where the job's OIDC token comes from.</summary>
    /// <param name="environment">Reads an environment variable.</param>
    /// <returns>The source, or <c>null</c> without one.</returns>
    public static IdTokenSource? Detect(Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        string? Get(string name) => environment(name) is { Length: > 0 } value ? value : null;
        var audience = Get(AudienceVariable);
        if (Get(Variable) is { } value)
        {
            return new IdTokenSource(IdTokenKind.Variable, value, null, null, audience);
        }

        if (Get("ACTIONS_ID_TOKEN_REQUEST_URL") is { } url && Get("ACTIONS_ID_TOKEN_REQUEST_TOKEN") is { } requestToken)
        {
            return new IdTokenSource(IdTokenKind.GitHub, null, url, requestToken, audience);
        }

        if (Get("BUILDKITE") == "true" && Get("BUILDKITE_AGENT_ACCESS_TOKEN") != null)
        {
            return new IdTokenSource(IdTokenKind.Buildkite, null, null, null, audience);
        }

        // CircleCI hands out OIDC tokens to jobs that use a context, and then sets CIRCLE_OIDC_TOKEN_V2.
        return Get("CIRCLECI") == "true" && Get("CIRCLE_OIDC_TOKEN_V2") != null ? new IdTokenSource(IdTokenKind.CircleCi, null, null, null, audience) : null;
    }

    /// <summary>Gets a token for an audience.</summary>
    /// <param name="http">The HTTP client.</param>
    /// <param name="audience">The audience: the server's URL, unless <c>VERSIONEER_AUDIENCE</c> says otherwise.</param>
    /// <param name="workingDirectory">The folder to run CI agents in.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The token.</returns>
    /// <exception cref="InvalidOperationException">No token could be had.</exception>
    public async Task<string> GetAsync(HttpClient http, string audience, string workingDirectory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        audience = this.Audience ?? audience;
        switch (this.Kind)
        {
            case IdTokenKind.Variable:
                return this.Value!;
            case IdTokenKind.GitHub:
                var separator = this.RequestUrl!.Contains('?', StringComparison.Ordinal) ? '&' : '?';
                using (var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"{this.RequestUrl}{separator}audience={Uri.EscapeDataString(audience)}")))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", this.RequestToken);
                    using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                    var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new InvalidOperationException($"GitHub Actions refused an OIDC token ({(int)response.StatusCode}). The job needs 'permissions: id-token: write'.");
                    }

                    using var document = JsonDocument.Parse(body);
                    return document.RootElement.TryGetProperty("value", out var token) && token.GetString() is { Length: > 0 } value
                        ? value
                        : throw new InvalidOperationException("GitHub Actions' token response has no 'value'.");
                }

            case IdTokenKind.Buildkite:
                return await RunAsync("buildkite-agent", workingDirectory, cancellationToken, "oidc", "request-token", "--audience", audience).ConfigureAwait(false);
            default:
                return await RunAsync("circleci", workingDirectory, cancellationToken, "run", "oidc", "get", "--claims", $$"""{"aud":"{{audience}}"}""").ConfigureAwait(false);
        }
    }

    private static async Task<string> RunAsync(string program, string workingDirectory, CancellationToken cancellationToken, params string[] arguments)
    {
        var (exitCode, output, error) = await Processes.RunAsync(program, workingDirectory, null, cancellationToken, arguments).ConfigureAwait(false);
        return exitCode == 0 && output.Trim() is { Length: > 0 } token
            ? token
            : throw new InvalidOperationException($"{program} {string.Join(' ', arguments)} gave no OIDC token: {error.Trim()}");
    }
}
