# 0001. Hand out stable versions from a counter that may have gaps

Status: Superseded by ADR 0024 and ADR 0025, 2026-12-20 (accepted 2026-11-26). Plan §3.1–3.5.

Note (2026-12-20): the server's counter is gone. `vnr` numbers above the release tags and pending markers in git (ADR
0024), a stable build takes the package's lease first (ADR 0022), and the server stores no versions and has no limit per
line (ADR 0025). Still true: prereleases take no number, a re-run gets its version back, and numbers may have gaps.

## Context

SPP finds the next version by reading the feed, so a CI build has to wait until the previous package is indexed on
nuget.org. A server can hand out the next number at once, but it can't know whether the build that got the number
will ever publish it. Reserving numbers needs leases, timeouts and a commit/abort callback, and a badly behaved build
script can leave reservations open and block other builds.

## Decision

Stable versions come from a counter per line that only goes up. A number is handed out and forgotten: no leases, no
commit, no abort, no callback. A failed build leaves a permanent gap. Prereleases never take a number; they are made
unique by the timestamp suffix, as in SPP. A re-run of the same CI run gets the same version back.

## Consequences

- Nothing ever blocks or needs cleaning up.
- Version numbers can have gaps (`1.2.5` missing between `1.2.4` and `1.2.6`). Consumers don't depend on consecutive
  numbers; a dense mode with leases can be added later if someone needs it.
- A per-line rate limit is needed so a looping pipeline can't burn through numbers.
