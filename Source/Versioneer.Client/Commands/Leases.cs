// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Leases.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Globalization;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.Api;

/// <summary>
/// Takes, waits for and releases a package's lease (ADR 0022), and retries lease-less stable requests while another
/// run holds it.
/// </summary>
internal static class Leases
{
    /// <summary>The lease value of a build that needs none: a prerelease.</summary>
    public const string None = "none";

    /// <summary>The problem code of a stable request made while another run holds the lease.</summary>
    public const string LeaseHeld = "LeaseHeld";

    /// <summary>How long a client holds the lease by default once it is acquired.</summary>
    public static readonly TimeSpan DefaultHold = TimeSpan.FromMinutes(15);

    /// <summary>How often a waiting client polls its place in line.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    /// <summary>How long a best-effort release may take.</summary>
    public static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long a lease-less stable request waits in all for another run's lease (<c>LeaseHeld</c>).</summary>
    public static readonly TimeSpan LeaseHeldWait = TimeSpan.FromMinutes(15);

    /// <summary>The wait between <c>LeaseHeld</c> retries when the server names none.</summary>
    private static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Takes the package's lease and waits in line until it is held, logging the place in line when it changes. When
    /// waiting fails or is cancelled (Ctrl-C, SIGTERM), the lease is released before the exception goes on.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="package">The package.</param>
    /// <param name="stage">The stage.</param>
    /// <param name="commit">The commit that is built, or <c>null</c>.</param>
    /// <param name="hold">How long to hold the lease once acquired.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The held lease.</returns>
    public static async Task<LeaseResponse> TakeAsync(Session session, string package, string stage, string? commit, TimeSpan hold, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var client = session.RequireClient;
        var body = new LeaseBody(stage, commit, session.Run?.RunId, NullIfEmpty(session.Context.Environment("GITHUB_RUN_ATTEMPT")), (int)Math.Ceiling(hold.TotalSeconds));
        var lease = await client.TakeLeaseAsync(package, body, cancellationToken).ConfigureAwait(false);
        try
        {
            var position = -1;
            while (!lease.IsHeld)
            {
                if (lease.IsEnded)
                {
                    throw new VersioneerApiException(410, "LeaseEnded", $"The lease {lease.Id} of {package} ended ({lease.EndReason}) while it waited in line.");
                }

                if (lease.Position != position)
                {
                    position = lease.Position;
                    session.Log($"Waiting for the lease of {package}: {position.ToString(CultureInfo.InvariantCulture)} {(position == 1 ? "run" : "runs")} ahead in line.");
                }

                await DelayAsync(session, PollInterval, cancellationToken).ConfigureAwait(false);
                lease = await client.PollLeaseAsync(package, lease.Id, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            await ReleaseAsync(session, package, lease.Id).ConfigureAwait(false);
            throw;
        }

        session.Log($"Holding the lease {lease.Id} of {package} (fence {lease.Fence.ToString(CultureInfo.InvariantCulture)}{(lease.HoldUntil is { } until ? $", until {until.ToString("u", CultureInfo.InvariantCulture)} at the latest" : string.Empty)}).");
        return lease;
    }

    /// <summary>
    /// Releases a lease, best effort: with a short timeout of its own, logging instead of failing. A lease the session
    /// released already isn't released again.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="package">The package.</param>
    /// <param name="id">The lease's ID.</param>
    /// <returns>A task.</returns>
    public static async Task ReleaseAsync(Session session, string package, Guid id)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!session.NoteReleased(id))
        {
            return;
        }

        using var timeout = new CancellationTokenSource(ReleaseTimeout);
        try
        {
            await session.RequireClient.ReleaseLeaseAsync(package, id, timeout.Token).ConfigureAwait(false);
            session.Log($"Released the lease {id} of {package}.");
        }
        catch (Exception exception) when (exception is VersioneerApiException or HttpRequestException or OperationCanceledException or FormatException)
        {
            session.Log($"vnr: warning: couldn't release the lease {id} of {package} ({exception.Message}); it lapses when the keeper stops renewing it.");
        }
    }

    /// <summary>
    /// Makes a lease-less stable request, waiting while another run holds the package's lease (<c>LeaseHeld</c>, 409)
    /// as the server's <c>Retry-After</c> says, up to <see cref="LeaseHeldWait"/> in all.
    /// </summary>
    /// <typeparam name="T">The result's type.</typeparam>
    /// <param name="session">The session.</param>
    /// <param name="package">The package.</param>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The result.</returns>
    public static async Task<T> RetryWhileHeldAsync<T>(Session session, string package, Func<Task<T>> request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);
        var waited = TimeSpan.Zero;
        while (true)
        {
            try
            {
                return await request().ConfigureAwait(false);
            }
            catch (VersioneerApiException exception) when (exception.Code == LeaseHeld)
            {
                var wait = exception.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero ? retryAfter : DefaultRetryAfter;
                if (waited + wait > LeaseHeldWait)
                {
                    throw new VersioneerApiException(exception.Status, exception.Code, $"{exception.Message} vnr waited {waited.TotalMinutes.ToString("0", CultureInfo.InvariantCulture)} minutes.", exception);
                }

                session.Log($"{exception.Message} Retrying in {wait.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s.");
                await DelayAsync(session, wait, cancellationToken).ConfigureAwait(false);
                waited += wait;
            }
        }
    }

    /// <summary>Parses a lease option: a lease ID, <see cref="None"/>, or blank.</summary>
    /// <param name="value">The option.</param>
    /// <param name="id">The lease ID, or <c>null</c> for <see cref="None"/> and blank.</param>
    /// <returns><c>true</c> for an ID or <see cref="None"/>; <c>false</c> when blank.</returns>
    /// <exception cref="FormatException">It is neither.</exception>
    public static bool TryParse(string? value, out Guid? id)
    {
        id = null;
        var trimmed = NextCommand.OptionValue(value);
        if (trimmed == null)
        {
            return false;
        }

        if (trimmed.Equals(None, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        id = Guid.TryParse(trimmed, out var parsed) ? parsed : throw new FormatException($"--lease '{trimmed}' is neither a lease ID from vnr prepare nor '{None}'.");
        return true;
    }

    /// <summary>Waits with the context's delay.</summary>
    /// <param name="session">The session.</param>
    /// <param name="delay">How long.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    internal static Task DelayAsync(Session session, TimeSpan delay, CancellationToken cancellationToken) =>
        (session.Context.Delay ?? Task.Delay)(delay, cancellationToken);

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
