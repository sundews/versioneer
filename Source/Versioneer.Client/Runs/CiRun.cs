// --------------------------------------------------------------------------------------------------------------------
// <copyright file="CiRun.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Runs;

using System;

/// <summary>The CI run <c>vnr</c> runs in, read from the CI system's environment variables.</summary>
/// <param name="Provider">The CI system, e.g. <c>github</c>, or <c>ci</c> for an unknown one.</param>
/// <param name="Ref">The git ref, e.g. <c>refs/heads/main</c>, or <c>null</c>.</param>
/// <param name="RunId">
/// The run's ID. A re-run of the same run has the same ID, so it gets the same version back (plan §3.4). Sent in the
/// deploy-key assertion.
/// </param>
/// <param name="CommitMessage">The commit message when the CI system provides it, or <c>null</c>.</param>
/// <param name="Commit">The commit the run builds when the CI system provides it, or <c>null</c> (ADR 0021).</param>
internal sealed record CiRun(string Provider, string? Ref, string? RunId, string? CommitMessage, string? Commit = null)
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
            return new("github", Get("GITHUB_REF"), Get("GITHUB_RUN_ID"), null, Get("GITHUB_SHA"));
        }

        if (Is("GITLAB_CI"))
        {
            var gitRef = Get("CI_COMMIT_TAG") is { } tag ? $"refs/tags/{tag}" : Heads(Get("CI_COMMIT_BRANCH") ?? Get("CI_COMMIT_REF_NAME"));
            return new("gitlab", gitRef, Get("CI_PIPELINE_ID"), Get("CI_COMMIT_MESSAGE"), Get("CI_COMMIT_SHA"));
        }

        if (Is("TF_BUILD"))
        {
            return new("azure-pipelines", Get("BUILD_SOURCEBRANCH"), Get("BUILD_BUILDID"), Get("BUILD_SOURCEVERSIONMESSAGE"), Get("BUILD_SOURCEVERSION"));
        }

        if (Is("BUILDKITE"))
        {
            var gitRef = Get("BUILDKITE_TAG") is { } tag ? $"refs/tags/{tag}" : Heads(Get("BUILDKITE_BRANCH"));
            return new("buildkite", gitRef, Get("BUILDKITE_BUILD_ID"), Get("BUILDKITE_MESSAGE"), Get("BUILDKITE_COMMIT"));
        }

        if (Is("CIRCLECI"))
        {
            var gitRef = Get("CIRCLE_TAG") is { } tag ? $"refs/tags/{tag}" : Heads(Get("CIRCLE_BRANCH"));
            return new("circleci", gitRef, Get("CIRCLE_WORKFLOW_ID"), null, Get("CIRCLE_SHA1"));
        }

        if (Get("JENKINS_URL") != null)
        {
            var branch = Get("GIT_BRANCH");
            if (branch != null && branch.StartsWith("origin/", StringComparison.Ordinal))
            {
                branch = branch["origin/".Length..];
            }

            return new("jenkins", Heads(branch), Get("BUILD_TAG"), null, Get("GIT_COMMIT"));
        }

        return Is("CI") ? new("ci", null, null, null, Get("GIT_COMMIT")) : null;
    }

    private static string? Heads(string? branch) =>
        branch == null ? null : branch.StartsWith("refs/", StringComparison.Ordinal) ? branch : $"refs/heads/{branch}";
}
