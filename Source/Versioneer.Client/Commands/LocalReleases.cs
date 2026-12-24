// --------------------------------------------------------------------------------------------------------------------
// <copyright file="LocalReleases.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Client.Commands;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Versioneer.Client.Api;
using Versioneer.Client.Configuration;
using Versioneer.Client.ReleaseStore;
using Versioneer.Domain.Ecosystems;
using Versioneer.Domain.Versioning;

/// <summary>
/// The release tags and pending markers of a command (ADR 0024): the naming, the repository's history and the store,
/// and the ways <c>vnr prepare</c> and <c>vnr conclude</c> read them.
/// </summary>
internal sealed class LocalReleases
{
    private readonly Session session;

    private LocalReleases(Session session, ReleaseNaming naming, IRepositoryHistory history, IReleaseStore store)
    {
        this.session = session;
        this.Naming = naming;
        this.History = history;
        this.Store = store;
    }

    /// <summary>Gets the naming of release tags and markers.</summary>
    public ReleaseNaming Naming { get; }

    /// <summary>Gets the repository's history.</summary>
    public IRepositoryHistory History { get; }

    /// <summary>Gets the store.</summary>
    public IReleaseStore Store { get; }

    /// <summary>Resolves the naming (<c>--tag-pattern</c> and <c>--remote</c> over <c>versioneer.yml</c>) and creates the store.</summary>
    /// <param name="session">The session.</param>
    /// <param name="tagPattern">The <c>--tag-pattern</c> option.</param>
    /// <param name="remote">The <c>--remote</c> option.</param>
    /// <returns>The releases.</returns>
    /// <exception cref="FormatException">The naming is invalid.</exception>
    public static LocalReleases Create(Session session, string? tagPattern, string? remote)
    {
        ArgumentNullException.ThrowIfNull(session);
        var naming = ReleaseNaming.Resolve(session.Config, Builds.OptionValue(tagPattern), Builds.OptionValue(remote));
        var (history, store) = session.Context.CreateReleaseStores(new ReleaseStoreSettings(session.Context.WorkingDirectory, naming));
        return new LocalReleases(session, naming, history, store);
    }

    /// <summary>
    /// Gets the scheme the client numbers with (ADR 0024): <c>--scheme</c>, else <c>scheme</c> in
    /// <c>versioneer.yml</c>, else <c>three-part</c>, checked against the package's ecosystem.
    /// </summary>
    /// <param name="config">The configuration.</param>
    /// <param name="schemeOption">The <c>--scheme</c> option.</param>
    /// <param name="package">The package, for its ecosystem.</param>
    /// <returns>The scheme, the ecosystem and the patch step that applies (<see cref="PatchSteps.For"/>).</returns>
    /// <exception cref="FormatException">The scheme is invalid, or the ecosystem doesn't support it.</exception>
    public static (VersioningScheme Scheme, IEcosystem Ecosystem, int PatchStep) Scheme(VersioneerConfig config, string? schemeOption, string package)
    {
        ArgumentNullException.ThrowIfNull(config);
        var (ecosystemName, _) = VersioneerClient.ParsePackage(package);
        if (!EcosystemRegistry.Default.TryGet(ecosystemName, out var ecosystem))
        {
            throw new FormatException($"The ecosystem '{ecosystemName}' of {package} isn't known: use nuget or semver.");
        }

        var name = Builds.OptionValue(schemeOption) ?? config.Scheme ?? VersioningScheme.ThreePartName;
        var scheme = VersioningErrors.Run(() => VersioningScheme.ParseFor(name, ecosystem));
        return (scheme, ecosystem, PatchSteps.For(scheme, config.PatchStep));
    }

    /// <summary>Gets a catalog without a release, e.g. the one a re-run reuses, so the base is the one before it.</summary>
    /// <param name="catalog">The catalog.</param>
    /// <param name="release">The release to leave out.</param>
    /// <returns>The catalog without every entry of the release's version.</returns>
    public static ReleaseCatalog Without(ReleaseCatalog catalog, ReleaseRef release)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(release);
        return new ReleaseCatalog([.. catalog.Entries.Where(x => !NuGet.Versioning.VersionComparer.Version.Equals(x.Version, release.Version))]);
    }

    /// <summary>
    /// Loads the catalog of a stable build, which holds the lease: fetches the release tags and markers first, then
    /// reads the local refs, merged into the commit or not.
    /// </summary>
    /// <param name="commit">The commit that is built.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The catalog and its base.</returns>
    /// <exception cref="ReleaseStoreException">git failed.</exception>
    public async Task<LoadedReleases> LoadForStableAsync(string commit, CancellationToken cancellationToken)
    {
        await this.Store.SyncAsync(cancellationToken).ConfigureAwait(false);
        this.session.Log($"Fetched the release tags ({this.Naming.TagPattern}) and pending markers ({this.Naming.MarkerPrefix}) from {this.Naming.RemoteName}.");
        var catalog = await ReleaseCatalogs.LoadAsync(this.Store, commit, ReleaseSource.Local, cancellationToken).ConfigureAwait(false);
        return new LoadedReleases(catalog, catalog.Base);
    }

    /// <summary>
    /// Loads the catalog of a prerelease, which takes no lease and fetches nothing: online, one <c>ls-remote</c> merged
    /// with the local refs; offline, or when <c>ls-remote</c> fails (with a warning), the local refs only. In a shallow
    /// clone the release base is the highest release on any history, with a log line (choice C4); outside a repository
    /// there is none.
    /// </summary>
    /// <param name="commit">The commit that is built, or <c>null</c>.</param>
    /// <param name="offline">Whether <c>--offline</c> was given.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The catalog and its base.</returns>
    /// <exception cref="ReleaseStoreException">git failed on the local refs.</exception>
    public async Task<LoadedReleases> LoadForPrereleaseAsync(string? commit, bool offline, CancellationToken cancellationToken)
    {
        var shallow = await this.History.IsShallowAsync(cancellationToken).ConfigureAwait(false);
        if (shallow == null)
        {
            this.session.Log("Not in a git repository: no release tags or pending markers are read.");
            return new LoadedReleases(new ReleaseCatalog([]), null);
        }

        string? head = null;
        if (commit != null)
        {
            head = await this.History.ResolveRevisionAsync(commit, cancellationToken).ConfigureAwait(false);
            if (head == null)
            {
                this.session.Log($"vnr: warning: the commit {ReleaseBase.Short(commit)} isn't in this repository, so no release is on its history.");
            }
        }

        ReleaseCatalog catalog;
        if (offline)
        {
            this.session.Log("--offline: the release tags and pending markers come from the local refs only.");
            catalog = await ReleaseCatalogs.LoadAsync(this.Store, head, ReleaseSource.Local, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            try
            {
                catalog = await ReleaseCatalogs.LoadAsync(this.Store, head, ReleaseSource.Remote, cancellationToken).ConfigureAwait(false);
            }
            catch (ReleaseStoreException exception)
            {
                this.session.Log($"vnr: warning: couldn't list the release tags and pending markers on {this.Naming.RemoteName} ({exception.Message}); the local refs only count.");
                catalog = await ReleaseCatalogs.LoadAsync(this.Store, head, ReleaseSource.Local, cancellationToken).ConfigureAwait(false);
            }
        }

        if (shallow == true)
        {
            var highest = catalog.Entries.Count > 0 ? catalog.Entries[0] : null;
            this.session.Log(highest == null
                ? "The clone is shallow, and no release tag or pending marker is known."
                : $"The clone is shallow, so vnr can't tell which releases are on its history: the release base is the highest release tag or pending marker on any history, {highest.Version.ToNormalizedString()}.");
            return new LoadedReleases(catalog, highest);
        }

        return new LoadedReleases(catalog, catalog.Base);
    }
}

/// <summary>A loaded catalog with the release base that counts.</summary>
/// <param name="Catalog">The release tags and pending markers.</param>
/// <param name="Base">The release base A, or <c>null</c>. For a prerelease in a shallow clone, the highest release on any history.</param>
internal sealed record LoadedReleases(ReleaseCatalog Catalog, ReleaseRef? Base);
