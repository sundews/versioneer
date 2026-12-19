// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TrustCommands.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.Api;
using Versioneer.Client.Configuration;

/// <summary><c>vnr trust</c>: trust policies for OIDC trusted publishing (plan §7.1).</summary>
internal static class TrustCommands
{
    /// <summary>GitHub.com's OIDC issuer.</summary>
    public const string GitHubIssuer = "https://token.actions.githubusercontent.com";

    /// <summary>
    /// Applies a trust policy file: the file's policies replace the ones its package has. For GitHub issuers, the IDs
    /// of the owner and repository are looked up and pinned unless the file gives them (or <c>--no-resolve</c>).
    /// Needs an admin token.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> ApplyAsync(CommandContext context, TrustApplyOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        var file = TrustFileReader.Load(context.FullPath(options.File));
        var account = options.Account ?? file.Account ?? throw new FormatException($"No account: use --account, or set account in {options.File}.");
        using var session = Session.Create(context, options.Server);
        var client = session.RequireClient;
        var policies = file.Policies.ToList();
        if (!options.NoResolve && policies.Any(NeedsIds))
        {
            var issuers = await client.ListIssuersAsync(cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < policies.Count; i++)
            {
                if (NeedsIds(policies[i]) && issuers.FirstOrDefault(x => x.Name == policies[i].Issuer) is { Kind: "github" } issuer)
                {
                    policies[i] = await ResolveGitHubIdsAsync(session, issuer, policies[i], cancellationToken).ConfigureAwait(false);
                }
            }
        }

        var applied = await client.ApplyTrustPoliciesAsync(account, new ApplyTrustBody(file.Package, policies, options.AllowProtected ? true : null), cancellationToken).ConfigureAwait(false);
        session.Log($"Applied {applied.Count} trust {(applied.Count == 1 ? "policy" : "policies")} for {file.Package} in {account}.");
        foreach (var policy in applied)
        {
            context.Out.WriteLine(Describe(policy));
        }

        return 0;
    }

    /// <summary>Lists an account's trust policies.</summary>
    /// <param name="context">The context.</param>
    /// <param name="server">The server options.</param>
    /// <param name="account">The account.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> ListAsync(CommandContext context, ServerOptions server, string account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var session = Session.Create(context, server);
        foreach (var policy in await session.RequireClient.ListTrustPoliciesAsync(account, cancellationToken).ConfigureAwait(false))
        {
            context.Out.WriteLine(Describe(policy));
        }

        return 0;
    }

    /// <summary>Deletes a trust policy. Needs an admin token.</summary>
    /// <param name="context">The context.</param>
    /// <param name="server">The server options.</param>
    /// <param name="account">The account.</param>
    /// <param name="name">The policy's name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> RemoveAsync(CommandContext context, ServerOptions server, string account, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var session = Session.Create(context, server);
        await session.RequireClient.DeleteTrustPolicyAsync(account, name, cancellationToken).ConfigureAwait(false);
        session.Log($"Removed the trust policy '{name}'.");
        return 0;
    }

    /// <summary>Describes a policy on one line.</summary>
    /// <param name="policy">The policy.</param>
    /// <returns>The description.</returns>
    public static string Describe(TrustPolicyResponse policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var parts = new List<string> { policy.Package, policy.Name, policy.Issuer, policy.Match.Repository };
        Add("ref", policy.Match.Refs);
        Add("workflow", policy.Match.Workflows);
        Add("environment", policy.Match.Environments);
        parts.Add("allow " + string.Join(',', policy.Allow));
        if (policy.Pins.Count > 0)
        {
            parts.Add("pinned " + string.Join(' ', policy.Pins.Select(x => $"{x.Path}={x.Id}")));
        }

        return string.Join("  ", parts);

        void Add(string name, IReadOnlyList<string>? values)
        {
            if (values != null)
            {
                parts.Add($"{name} {string.Join(',', values)}");
            }
        }
    }

    private static bool NeedsIds(TrustPolicyBody policy) =>
        policy.Match.OwnerId == null || (policy.Match.RepositoryId == null && !policy.Match.Repository.Contains('*', StringComparison.Ordinal));

    /// <summary>Looks up a GitHub owner's and repository's IDs, so the policy is pinned from the start (plan §7.1).</summary>
    private static async Task<TrustPolicyBody> ResolveGitHubIdsAsync(Session session, OidcIssuerResponse issuer, TrustPolicyBody policy, CancellationToken cancellationToken)
    {
        var apiUrl = session.Context.Environment("GITHUB_API_URL");
        if (string.IsNullOrEmpty(apiUrl))
        {
            apiUrl = issuer.Issuer == GitHubIssuer ? "https://api.github.com" : null;
        }

        if (apiUrl == null)
        {
            session.Log($"Policy '{policy.Name}': {issuer.Issuer} isn't GitHub.com; set GITHUB_API_URL, or the IDs are pinned when the first token is exchanged.");
            return policy;
        }

        var repository = policy.Match.Repository;
        var slash = repository.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0)
        {
            return policy;
        }

        var token = session.Context.Environment("GITHUB_TOKEN") is { Length: > 0 } value ? value : null;
        var match = policy.Match;
        if (!repository.Contains('*', StringComparison.Ordinal))
        {
            using var document = await GetAsync(session, $"{apiUrl.TrimEnd('/')}/repos/{repository}", token, policy.Name, cancellationToken).ConfigureAwait(false);
            match = match with
            {
                RepositoryId = match.RepositoryId ?? Id(document.RootElement),
                OwnerId = match.OwnerId ?? (document.RootElement.TryGetProperty("owner", out var owner) ? Id(owner) : null),
            };
        }
        else if (match.OwnerId == null)
        {
            using var document = await GetAsync(session, $"{apiUrl.TrimEnd('/')}/users/{repository[..slash]}", token, policy.Name, cancellationToken).ConfigureAwait(false);
            match = match with { OwnerId = Id(document.RootElement) };
        }

        return policy with { Match = match };
    }

    private static async Task<JsonDocument> GetAsync(Session session, string url, string? token, string policy, CancellationToken cancellationToken)
    {
        var http = session.Http!;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        if (token != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var reason = response.StatusCode == HttpStatusCode.NotFound
                    ? "it doesn't exist, or it is private (set GITHUB_TOKEN)"
                    : $"{(int)response.StatusCode} {response.ReasonPhrase}";
                throw new FormatException($"Policy '{policy}': GitHub can't look up {url}: {reason}. Set repositoryId and ownerId in the file, or use --no-resolve to pin them when the first token is exchanged.");
            }

            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new FormatException($"Policy '{policy}': GitHub can't be reached ({exception.Message}). Set repositoryId and ownerId in the file, or use --no-resolve.", exception);
        }
    }

    private static string? Id(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
            ? id.GetInt64().ToString(CultureInfo.InvariantCulture)
            : null;
}

/// <summary>The options of <c>vnr trust apply</c>.</summary>
/// <param name="Server">The server options.</param>
/// <param name="File">The trust policy file.</param>
/// <param name="Account">The account, or <c>null</c> to take it from the file.</param>
/// <param name="NoResolve">Whether to leave the GitHub IDs to be pinned on first use.</param>
/// <param name="AllowProtected">Admin override for a protected name.</param>
internal sealed record TrustApplyOptions(ServerOptions Server, string File, string? Account = null, bool NoResolve = false, bool AllowProtected = false);
