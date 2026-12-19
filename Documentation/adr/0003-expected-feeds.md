# 0003. Watch expected feeds instead of a publish callback

Status: Accepted, 2026-11-26. Plan §4. Extended to every package manager by ADR 0011.

## Context

With gaps allowed (ADR 0001), the server doesn't need to know whether a version was published to stay correct. It's
still useful to know, to show gaps, to catch versions pushed outside Versioneer, and to make retried bumps safe
(ADR 0002). A callback from the build would bring back the "badly behaved build" problem.

## Decision

Each package lists the feeds its versions are expected on. A background worker watches them (NuGet v3 flat container
first) and marks allocations `seen`, `gap` or `unknown`. Versions seen on a feed raise the counter. The public
instance watches public feeds only; existing versions on private feeds are uploaded once with `vnr import`, run where
the feed credentials already are.

## Consequences

- No callback and no extra CI step.
- Feed status catches up eventually; the counter never waits for it.
- Self-hosted instances may store read-only credentials for private feeds.
