// --------------------------------------------------------------------------------------------------------------------
// <copyright file="Cases.cs" company="Sundews">
// Copyright (c) Sundews. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Versioneer.Development.SppVectorGenerator;

using System.Collections.Generic;
using Sundew.Packaging.Versioning;

/// <summary>The case matrix. Add cases here and regenerate; never edit the JSON by hand.</summary>
internal static class Cases
{
    private const string Stable = "production";
    private const string Dev = "dev";
    private const string DefaultFormat = "u{DateTime}-{Stage}-{Postfix}";
    private static readonly string[] None = [];

    public static IEnumerable<VectorCase> All()
    {
        var p = VersioningMode.AutomaticLatestPatch;

        // AutomaticLatestPatch: the counter runs in Major.Minor. Prereleases never count.
        yield return new("latest-patch/stable/empty-line-uses-base", p, "1.2.0", true, Stable, None);
        yield return new("latest-patch/stable/empty-line-keeps-base-patch", p, "1.2.7", true, Stable, None);
        yield return new("latest-patch/stable/increments-latest", p, "1.2.0", true, Stable, ["1.2.0", "1.2.1", "1.2.4"]);
        yield return new("latest-patch/stable/base-patch-ignored-when-line-has-versions", p, "1.2.7", true, Stable, ["1.2.3"]);
        yield return new("latest-patch/stable/unordered-known-versions", p, "1.2.0", true, Stable, ["1.2.9", "1.2.10", "1.2.2"]);
        yield return new("latest-patch/stable/prereleases-ignored", p, "1.2.0", true, Stable, ["1.2.3", "1.2.5-u20261101-000000-dev"]);
        yield return new("latest-patch/stable/only-prereleases-uses-base", p, "1.2.0", true, Stable, ["1.2.0-u20261101-000000-dev"]);
        yield return new("latest-patch/stable/other-lines-ignored", p, "1.2.0", true, Stable, ["1.1.9", "1.3.0", "2.2.5"]);
        yield return new("latest-patch/stable/known-metadata-ignored", p, "1.2.0", true, Stable, ["1.2.3+abc"]);
        yield return new("latest-patch/stable/known-revision-dropped", p, "1.2.0", true, Stable, ["1.2.3.4"]);
        yield return new("latest-patch/stable/two-part-base", p, "1.2", true, Stable, ["1.2.1"]);
        yield return new("latest-patch/stable/major-zero", p, "0.1.0", true, Stable, ["0.1.0"]);
        yield return new("latest-patch/prerelease/empty-line", p, "1.2.0", false, Dev, None);
        yield return new("latest-patch/prerelease/next-after-latest-stable", p, "1.2.0", false, Dev, ["1.2.4"]);
        yield return new("latest-patch/prerelease/ignores-prereleases", p, "1.2.0", false, Dev, ["1.2.4", "1.2.5-u20261101-000000-dev"]);

        // AutomaticLatestRevision: the counter runs in Major.Minor.Patch.
        var r = VersioningMode.AutomaticLatestRevision;
        yield return new("latest-revision/stable/empty-line-uses-base", r, "1.2.3", true, Stable, None);
        yield return new("latest-revision/stable/first-revision", r, "1.2.3", true, Stable, ["1.2.3"]);
        yield return new("latest-revision/stable/increments-latest", r, "1.2.3", true, Stable, ["1.2.3", "1.2.3.1", "1.2.3.4"]);
        yield return new("latest-revision/stable/other-patches-ignored", r, "1.2.3", true, Stable, ["1.2.2.9", "1.2.4.1"]);
        yield return new("latest-revision/stable/base-revision-ignored-when-line-has-versions", r, "1.2.3.8", true, Stable, ["1.2.3.2"]);
        yield return new("latest-revision/stable/empty-line-keeps-base-revision", r, "1.2.3.8", true, Stable, None);
        yield return new("latest-revision/prerelease/next-after-latest-stable", r, "1.2.3", false, Dev, ["1.2.3.4"]);

        // IncrementPatchIfStableExistForPrerelease: stable builds are left as-is.
        var i = VersioningMode.IncrementPatchIfStableExistForPrerelease;
        yield return new("increment-if-exists/stable/as-is", i, "1.2.3", true, Stable, ["1.2.3"]);
        yield return new("increment-if-exists/prerelease/not-existing", i, "1.2.3", false, Dev, ["1.2.2"]);
        yield return new("increment-if-exists/prerelease/existing", i, "1.2.3", false, Dev, ["1.2.3"]);
        yield return new("increment-if-exists/prerelease/existing-with-metadata", i, "1.2.3", false, Dev, ["1.2.3+abc"]);
        yield return new("increment-if-exists/prerelease/only-prerelease-exists", i, "1.2.3", false, Dev, ["1.2.3-u20261101-000000-dev"]);

        // AlwaysIncrementPatch and NoChange: nothing is taken from the counter.
        var a = VersioningMode.AlwaysIncrementPatch;
        var n = VersioningMode.NoChange;
        yield return new("always-increment/stable", a, "1.2.3", true, Stable, ["9.9.9"]);
        yield return new("always-increment/prerelease", a, "1.2.3", false, Dev, None);
        yield return new("always-increment/stable/revision-dropped", a, "1.2.3.4", true, Stable, None);
        yield return new("no-change/stable", n, "1.2.3", true, Stable, ["1.2.3"]);
        yield return new("no-change/stable/revision-kept", n, "1.2.3.4", true, Stable, None);
        yield return new("no-change/prerelease", n, "1.2.3", false, Dev, None);

        // Default prerelease label: [prefix-]u{DateTime}[-stage][-postfix], with invalid characters replaced by '-'.
        yield return new("prerelease-default/stage-only", n, "1.0.0", false, "ci", None);
        yield return new("prerelease-default/prefix", n, "1.0.0", false, Dev, None, Prefix: "pre");
        yield return new("prerelease-default/postfix", n, "1.0.0", false, Dev, None, Postfix: "my-feature");
        yield return new("prerelease-default/prefix-and-postfix", n, "1.0.0", false, Dev, None, Prefix: "pre", Postfix: "post");
        yield return new("prerelease-default/postfix-invalid-characters", n, "1.0.0", false, Dev, None, Postfix: "feature/my_thing#2");
        yield return new("prerelease-default/empty-stage", n, "1.0.0", false, string.Empty, None);

        // Prerelease format strings.
        yield return new("prerelease-format/default-with-postfix", n, "1.0.0", false, Dev, None, DefaultFormat, Postfix: "my-feature");
        yield return new("prerelease-format/default-empty-postfix-trimmed", n, "1.0.0", false, Dev, None, DefaultFormat);
        yield return new("prerelease-format/stage-only", n, "1.0.0", false, "integration", None, "u{DateTime}-{Stage}");
        yield return new("prerelease-format/prefix", n, "1.0.0", false, Dev, None, "{Prefix}-u{DateTime}-{Stage}", Prefix: "pre");
        yield return new("prerelease-format/empty-prefix-trimmed", n, "1.0.0", false, Dev, None, "{Prefix}-u{DateTime}-{Stage}");
        yield return new("prerelease-format/dots-collapsed", n, "1.0.0", false, Dev, None, "{Stage}..{Postfix}.x");
        yield return new("prerelease-format/datetime-value-format", n, "1.0.0", false, Dev, None, "{Stage}.{DateTimeValue:yyyyMMddHHmm}");
        yield return new("prerelease-format/metadata", n, "1.0.0", false, Dev, None, "{Stage}-{Metadata}", Metadata: "a1b2c3");
        yield return new("prerelease-format/parameter", n, "1.0.0", false, Dev, None, "{Stage}-{Parameter}", Parameter: "p42");
        yield return new("prerelease-format/postfix-not-sanitized", n, "1.0.0", false, Dev, None, DefaultFormat, Postfix: "feature/my_thing");
        yield return new("prerelease-format/with-latest-patch", p, "1.2.0", false, Dev, ["1.2.4"], DefaultFormat, Postfix: "x");
        yield return new("prerelease-format/ignored-for-stable", p, "1.2.0", true, Stable, ["1.2.4"], DefaultFormat, Postfix: "x");

        // Metadata.
        yield return new("metadata/stable", p, "1.2.0", true, Stable, ["1.2.4"], Metadata: "a1b2c3");
        yield return new("metadata/prerelease", p, "1.2.0", false, Dev, ["1.2.4"], Metadata: "a1b2c3");
        yield return new("metadata/base-metadata-wins", n, "1.2.3+fromBase", true, Stable, None, Metadata: "a1b2c3");
        yield return new("metadata/format-stage-and-metadata", n, "1.2.3", true, Stable, None, Metadata: "a1b2c3", MetadataFormat: "{Stage}.{Metadata}");
        yield return new("metadata/format-datetime", n, "1.2.3", true, Stable, None, Metadata: "a1b2c3", MetadataFormat: "{DateTime}.{Metadata}");
        yield return new("metadata/format-empty-metadata-trimmed", n, "1.2.3", true, Stable, None, MetadataFormat: "{Metadata}-{Stage}");
        yield return new("metadata/format-parameter", n, "1.2.3", false, Dev, None, Metadata: "a1b2c3", MetadataFormat: "{Parameter}.{Metadata}", Parameter: "p42");

        // Force version: overrides everything, including the mode and the counter.
        yield return new("force-version/literal", p, "4.5.6", true, Stable, ["4.5.9"], ForceVersion: "1.2.3");
        yield return new("force-version/literal-prerelease", p, "4.5.6", true, Stable, None, ForceVersion: "1.2.3-pre");
        yield return new("force-version/format", p, "4.5.6", false, Dev, ["4.5.9"], ForceVersion: "{Major}.{Minor}.99");
        yield return new("force-version/invalid-falls-through", p, "4.5.6", true, Stable, ["4.5.9"], ForceVersion: "not-a-version");

        // Version format: reformats the base, then behaves as NoChange.
        yield return new("version-format/stable", p, "1.2.3", true, Stable, ["1.2.9"], VersionFormat: "{Major}.{Minor}.{Patch}.42");
        yield return new("version-format/prerelease", p, "1.2.3", false, Dev, ["1.2.9"], VersionFormat: "{Major}.{Minor}.{Patch}.42");
        yield return new("version-format/invalid-falls-through", p, "1.2.3", true, Stable, ["1.2.9"], VersionFormat: "x{Major}");
    }
}
