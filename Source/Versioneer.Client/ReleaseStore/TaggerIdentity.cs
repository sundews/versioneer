// --------------------------------------------------------------------------------------------------------------------
// <copyright file="TaggerIdentity.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

using System;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Who and when the tag objects of pending markers and release tags name as their tagger: <c>GIT_COMMITTER_NAME</c>
/// and <c>GIT_COMMITTER_EMAIL</c>, else git's <c>user.name</c> and <c>user.email</c>, else
/// <c>vnr &lt;vnr@users.noreply.invalid&gt;</c>, so a runner needs no git identity; the time is the given clock's, in UTC.
/// </summary>
internal sealed class TaggerIdentity
{
    /// <summary>The name used when neither the environment nor git's configuration gives one.</summary>
    public const string DefaultName = "vnr";

    /// <summary>The email used when neither the environment nor git's configuration gives one.</summary>
    public const string DefaultEmail = "vnr@users.noreply.invalid";

    private readonly Func<string, string?> environment;
    private (string Name, string Email)? resolved;

    /// <summary>Initializes a new instance of the <see cref="TaggerIdentity"/> class.</summary>
    /// <param name="environment">Reads an environment variable.</param>
    /// <param name="utcNow">The clock.</param>
    public TaggerIdentity(Func<string, string?> environment, Func<DateTime> utcNow)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(utcNow);
        this.environment = environment;
        this.UtcNow = utcNow;
    }

    /// <summary>Gets the clock.</summary>
    public Func<DateTime> UtcNow { get; }

    /// <summary>Formats a tagger line's value: <c>Name &lt;email&gt; &lt;unix seconds&gt; +0000</c>.</summary>
    /// <param name="name">The name.</param>
    /// <param name="email">The email.</param>
    /// <param name="time">The time; a local time is converted to UTC.</param>
    /// <returns>The value.</returns>
    public static string Format(string name, string email, DateTime time)
    {
        var utc = time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : DateTime.SpecifyKind(time, DateTimeKind.Utc);
        var seconds = new DateTimeOffset(utc).ToUnixTimeSeconds();
        return $"{Clean(name) ?? DefaultName} <{Clean(email) ?? DefaultEmail}> {seconds.ToString(CultureInfo.InvariantCulture)} +0000";
    }

    /// <summary>Resolves the identity once, then formats the tagger line's value with the clock's time.</summary>
    /// <param name="readConfig">Reads a git configuration value, e.g. <c>user.name</c>, or gives <c>null</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The value, e.g. <c>vnr &lt;vnr@users.noreply.invalid&gt; 1798280430 +0000</c>.</returns>
    public async Task<string> FormatAsync(Func<string, CancellationToken, Task<string?>> readConfig, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(readConfig);
        if (this.resolved is not { } identity)
        {
            var name = Clean(this.environment("GIT_COMMITTER_NAME")) ?? Clean(await readConfig("user.name", cancellationToken).ConfigureAwait(false));
            var email = Clean(this.environment("GIT_COMMITTER_EMAIL")) ?? Clean(await readConfig("user.email", cancellationToken).ConfigureAwait(false));
            identity = (name ?? DefaultName, email ?? DefaultEmail);
            this.resolved = identity;
        }

        return Format(identity.Name, identity.Email, this.UtcNow());
    }

    // git refuses '<', '>' and line breaks in an identity, and trims it.
    private static string? Clean(string? value)
    {
        if (value == null)
        {
            return null;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (character is not ('<' or '>') && !char.IsControl(character))
            {
                builder.Append(character);
            }
        }

        var cleaned = builder.ToString().Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }
}
