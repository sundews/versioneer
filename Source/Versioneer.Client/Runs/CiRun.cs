// --------------------------------------------------------------------------------------------------------------------
// <copyright file="CiRun.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Runs;

using System;
using System.Globalization;

/// <summary>The CI run <c>vnr</c> runs in, read from the CI system's environment variables.</summary>
/// <param name="Provider">The CI system, e.g. <c>github</c>, or <c>ci</c> for an unknown one.</param>
/// <param name="Ref">The git ref, e.g. <c>refs/heads/main</c>, or <c>null</c>.</param>
/// <param name="RunId">
/// The run's ID. A re-run of the same run has the same ID, so it gets the same lease and version back (plan §3.4).
/// </param>
/// <param name="CommitMessage">The commit message when the CI system provides it, or <c>null</c>.</param>
/// <param name="Commit">The commit the run builds when the CI system provides it, or <c>null</c> (ADR 0021).</param>
/// <param name="Host">
/// The CI system's host, e.g. <c>github.com</c> or <c>dev.azure.com/org</c>, or <c>null</c>: the first part of the run
/// identity (<see cref="RunIdentity"/>).
/// </param>
/// <param name="Repository">The repository or pipeline as the CI system names it, e.g. <c>owner/repo</c>, or <c>null</c>.</param>
/// <param name="Attempt">The attempt of the run, counted from 1, when the CI system provides it, or <c>null</c>.</param>
internal sealed record CiRun(string Provider, string? Ref, string? RunId, string? CommitMessage, string? Commit = null, string? Host = null, string? Repository = null, int? Attempt = null)
{
    /// <summary>Detects the CI system.</summary>
    /// <param name="environment">Reads an environment variable.</param>
    /// <returns>The run, or <c>null</c> outside CI.</returns>
    public static CiRun? Detect(Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        string? Get(string name) => environment(name) is { Length: > 0 } value ? value : null;
        bool Is(string name) => Get(name) is { } value && (value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1");

        if (Is("GITHUB_ACTIONS"))
        {
            return new("github", Get("GITHUB_REF"), Get("GITHUB_RUN_ID"), null, Get("GITHUB_SHA"), UrlHost(Get("GITHUB_SERVER_URL"), false), Get("GITHUB_REPOSITORY"), Count(Get("GITHUB_RUN_ATTEMPT"), 0));
        }

        if (Is("GITLAB_CI"))
        {
            var gitRef = Get("CI_COMMIT_TAG") is { } tag ? $"refs/tags/{tag}" : Heads(Get("CI_COMMIT_BRANCH") ?? Get("CI_COMMIT_REF_NAME"));
            return new("gitlab", gitRef, Get("CI_PIPELINE_ID"), Get("CI_COMMIT_MESSAGE"), Get("CI_COMMIT_SHA"), Get("CI_SERVER_HOST"), Get("CI_PROJECT_PATH"));
        }

        if (Is("TF_BUILD"))
        {
            var repository = Get("SYSTEM_TEAMPROJECT") is { } project && Get("BUILD_REPOSITORY_NAME") is { } name ? $"{project}/{name}" : null;
            return new("azure-pipelines", Get("BUILD_SOURCEBRANCH"), Get("BUILD_BUILDID"), Get("BUILD_SOURCEVERSIONMESSAGE"), Get("BUILD_SOURCEVERSION"), UrlHost(Get("SYSTEM_COLLECTIONURI"), true), repository, Count(Get("SYSTEM_JOBATTEMPT"), 0));
        }

        if (Is("BUILDKITE"))
        {
            var gitRef = Get("BUILDKITE_TAG") is { } tag ? $"refs/tags/{tag}" : Heads(Get("BUILDKITE_BRANCH"));
            var repository = Get("BUILDKITE_ORGANIZATION_SLUG") is { } organization && Get("BUILDKITE_PIPELINE_SLUG") is { } pipeline ? $"{organization}/{pipeline}" : null;
            return new("buildkite", gitRef, Get("BUILDKITE_BUILD_ID"), Get("BUILDKITE_MESSAGE"), Get("BUILDKITE_COMMIT"), "buildkite.com", repository, Count(Get("BUILDKITE_RETRY_COUNT"), 1));
        }

        if (Is("CIRCLECI"))
        {
            var gitRef = Get("CIRCLE_TAG") is { } tag ? $"refs/tags/{tag}" : Heads(Get("CIRCLE_BRANCH"));
            var repository = Get("CIRCLE_PROJECT_USERNAME") is { } user && Get("CIRCLE_PROJECT_REPONAME") is { } name ? $"{user}/{name}" : null;
            return new("circleci", gitRef, Get("CIRCLE_WORKFLOW_ID"), null, Get("CIRCLE_SHA1"), "circleci.com", repository);
        }

        if (Get("JENKINS_URL") != null)
        {
            var branch = Get("GIT_BRANCH");
            if (branch != null && branch.StartsWith("origin/", StringComparison.Ordinal))
            {
                branch = branch["origin/".Length..];
            }

            return new("jenkins", Heads(branch), Get("BUILD_TAG"), null, Get("GIT_COMMIT"), UrlHost(Get("JENKINS_URL"), false), Get("JOB_NAME"));
        }

        return Is("CI") ? new("ci", null, null, null, Get("GIT_COMMIT")) : null;
    }

    private static string? Heads(string? branch) =>
        branch == null ? null : branch.StartsWith("refs/", StringComparison.Ordinal) ? branch : $"refs/heads/{branch}";

    /// <summary>Gets the host of a URL, with its port when it isn't the default, and its path when asked for.</summary>
    /// <param name="url">The URL, or <c>null</c>.</param>
    /// <param name="withPath">Whether to add the path, e.g. the organization in <c>https://dev.azure.com/org/</c>.</param>
    /// <returns>The host, e.g. <c>dev.azure.com/org</c>, or <c>null</c> when the URL is missing or not absolute.</returns>
    private static string? UrlHost(string? url, bool withPath)
    {
        if (url == null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            return null;
        }

        var host = uri.Authority.ToLowerInvariant();
        var path = withPath ? uri.AbsolutePath.Trim('/') : string.Empty;
        return path.Length == 0 ? host : $"{host}/{path}";
    }

    /// <summary>Reads an attempt counter.</summary>
    /// <param name="value">The value, or <c>null</c>.</param>
    /// <param name="add">What to add to make it count from 1: 1 for a retry count that starts at 0.</param>
    /// <returns>The attempt, or <c>null</c> when the value is missing or isn't a count.</returns>
    private static int? Count(string? value, int add) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number + add >= 1 ? number + add : null;
}
