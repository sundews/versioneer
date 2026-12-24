// --------------------------------------------------------------------------------------------------------------------
// <copyright file="PushRefStatus.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.ReleaseStore;

using System;
using System.Text.RegularExpressions;

/// <summary>
/// The status of one ref in the output of <c>git push --porcelain</c>: <c>&lt;flag&gt;\t&lt;from&gt;:&lt;to&gt;\t&lt;summary&gt;</c>.
/// </summary>
/// <param name="Flag">
/// <c>' '</c> fast-forward, <c>'+'</c> forced, <c>'-'</c> deleted, <c>'*'</c> new, <c>'='</c> up to date, <c>'!'</c>
/// rejected or failed.
/// </param>
/// <param name="From">The source, e.g. an object ID; empty for a deletion.</param>
/// <param name="To">The remote ref, e.g. <c>refs/versioneer/pending/v.1.3.20</c>.</param>
/// <param name="Summary">The summary, e.g. <c>[new reference]</c> or <c>[rejected] (stale info)</c>.</param>
internal sealed partial record PushRefStatus(char Flag, string From, string To, string Summary)
{
    /// <summary>Gets a value indicating whether git updated the ref, or found it up to date.</summary>
    public bool Succeeded => this.Flag is ' ' or '+' or '-' or '*' or '=';

    /// <summary>
    /// Gets a value indicating whether git refused the push because the remote ref already exists or moved since it was
    /// read: <c>[rejected] (stale info)</c>, <c>(fetch first)</c> or <c>(already exists)</c>. For a create-only push this
    /// means another run took the ref.
    /// </summary>
    public bool IsTaken => this.Flag == '!' && TakenSummary().IsMatch(this.Summary);

    /// <summary>
    /// Gets the reason git or the host gave for a rejection, e.g. <c>deny updating a hidden ref</c> from
    /// <c>[remote rejected] (deny updating a hidden ref)</c>, or the summary when it has no reason in parentheses.
    /// </summary>
    public string Reason
    {
        get
        {
            var open = this.Summary.IndexOf('(', StringComparison.Ordinal);
            return open >= 0 && this.Summary.EndsWith(')') ? this.Summary[(open + 1)..^1] : this.Summary;
        }
    }

    [GeneratedRegex(@"^\[rejected\] \((?:stale info|fetch first|already exists)\)$", RegexOptions.CultureInvariant)]
    private static partial Regex TakenSummary();
}
