// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Program.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Server;

using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

/// <summary>Entry point of the Versioneer server.</summary>
public static class Program
{
    /// <summary>
    /// Starts the server, or with <c>--health-check</c> checks a running one: the container image has no shell or
    /// curl, so its <c>HEALTHCHECK</c> runs the server binary itself.
    /// </summary>
    /// <param name="args">The command line arguments.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> Main(string[] args)
    {
        if (args is ["--health-check", ..])
        {
            return await HealthCheck.RunAsync(args.Length > 1 ? args[1] : null, System.Console.Error, CancellationToken.None).ConfigureAwait(false);
        }

        // Whatever the machine's language is; only the database driver needs the others.
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        var app = ServerApp.Build(args);
        await ServerApp.InitializeAsync(app, CancellationToken.None).ConfigureAwait(false);
        await app.RunAsync().ConfigureAwait(false);
        return 0;
    }
}
