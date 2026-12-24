# 0002. Store the current line on the server; bump is a one-off request

Status: Accepted, 2026-11-26. Plan §3.3. Cases: `Spec/bump-vectors.json`.
The mode rules (`patch` for revision modes, fixed modes rejecting a bump) are superseded by ADR 0010.
Note (2026-12-15): extended by ADR 0021. A stable request that names its release base (`lineBase`, `analysisBase`)
bumps from that release's line instead of the current line, without the repeated-bump rule, and `patch` is then the
next patch in `three-part` too; requests without one follow this record.
Note (2026-12-15): ADR 0022 replaces that release base with the one a stable build stores on the package's lease;
the bump applies to it as above, and `patch` is no bump on `three-part` there.
Note (2026-12-20): `vnr next` is removed by ADR 0024 (decision 13); `vnr conclude --bump` (or `--analysis`) gives
the one-off bump, applied by `vnr` to the release tags and pending markers.
Note (2026-12-20): partly superseded by ADR 0025. The server stores no current line any more, and the rule for repeated
bumps is gone with it. That a bump is a one-off request of the current run stays.

## Context

Today the line (`Major.Minor`) comes from the csproj version, and a new major or minor means editing it. A
"NewMajor"/"NewMinor" mode was requested. A mode is workflow configuration, though: if it said "new major", every
release build would bump the major.

## Decision

Each package has a current line stored on the server. Clients may leave out the base and get the current line.
A separate `bump` setting (`none`, `minor`, `major`, and `patch` for revision modes) asks for a new line. The client
takes the bump from the current run only (a commit-message regex, a workflow input, or `vnr next --bump`).

- A base above the current line moves the line up; a base below it is a maintenance line and leaves it alone.
- A bump applies to the current line, not to a lower base.
- Prereleases, with or without a bump, never move the line.
- A repeated bump of the same kind doesn't bump again while nothing in the current line has been seen on a feed (or,
  without an expected feed, within 24 hours).
- A package with no line yet needs a base for its first request.
- Modes that take nothing from the counter (`AlwaysIncrementPatch`, `NoChange`) reject a bump.

## Consequences

- Bumping no longer needs a commit to the csproj.
- Retrying a failed release doesn't skip a major version.
- The last four rules above were settled while writing the cases and can still be revisited.
