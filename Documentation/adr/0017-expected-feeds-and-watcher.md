# 0017. Expected feeds, the job queue and feed checks, as built in Phase 5

Status: Superseded by ADR 0025, 2026-12-20 (accepted 2026-11-30). Plan §3.3, §4, §9, §12, §12.1. Extended ADR 0003,
ADR 0011 and ADR 0016.
Note (2026-12-20): `vnr status` is removed by ADR 0024 (decision 13); the statuses stay in the server's API
(`GET …/versions/{version}`, `GET …/versions?status=…`, `latest?status=seen`). `vnr import` is removed too, so the
last consequence below is left with feed credentials; the import on package creation stays with the server until it
shrinks.
Note (2026-12-20): superseded by ADR 0025, the server shrink: expected feeds, the job table, the worker, the checks and
syncs, the import on package creation and `vnr feeds` are removed. The first lease of a package reads no feed.

## Context

With the feed sources in place (ADR 0016), Versioneer can watch the feeds a package's versions are expected on: mark
each allocation `seen`, `gap` or `unknown`, notice versions pushed outside Versioneer, import a new package's existing
versions, and make re-bumps safe (plan §3.3). That needs a place for expected feeds, a job queue that works across
instances, and rules for when a version counts as seen. The plan left several of these open.

## Decision

- **Expected feeds** are stored per package (`expected_feeds`): source type, canonical URL and name as in ADR 0016,
  the resulting feed ID (`type:url[#name]`, the `observations.feed` of its versions) and optionally the stages whose
  versions are expected there (none: every stage). `packages.has_expected_feed` is kept in step. They are set by the
  admin, as a whole list (`PUT /v1/packages/{ecosystem}/{name}/feeds`), and read by anyone who may read the package
  (`GET`). `vnr feeds list|add|remove|sync` uses them. Co-versioned IDs and `expectedFeeds` in `versioneer.yml` come
  later: a CI job would need admin rights to change server settings.
- **A default expected feed**: a new `nuget` package gets nuget.org (`nuget-v3`, `https://api.nuget.org/v3/index.json`)
  when the server may fetch it (on the allow-list) and `Versioneer:Feeds:DefaultExpectedFeeds` is on (default). Other
  ecosystems have no default. Every path that creates a package gives it: the first `next` or `record`,
  `POST /v1/packages/{ecosystem}/{name}` and a `versions:import` of a package that didn't exist; `PUT …/feeds` sets
  the feeds itself.
- **Seen** means the version is on an expected feed for its stage, in any state (unlisted, yanked and unpublished
  versions were published). `IsStableVersionSeenAsync`, which decides safe re-bumps, now counts only observations
  from the package's expected feeds, not imports from git tags or files. `latest?status=seen` counts the same
  observations (and `seen` allocations).
- **Safe re-bumps** (plan §3.3): a repeated bump continues the current line while no stable version in it is seen,
  without a time limit, but only once at least one stable version of the package has been seen on one of its expected
  feeds (`IsAnyStableVersionSeenAsync`). Until then, an expected feed that never saw the package (wrong URL, feed not
  readable, nothing published yet) says nothing about whether the bump was published, so the 24-hour rule applies, as
  for packages without an expected feed. The shared bump vectors keep their meaning: a case with `hasExpectedFeed`
  describes a package its feed has seen before (`Spec/README.md`).
- **The job queue** is a table (`jobs`): kind (`check` or `sync`), package, allocation, a unique key for scheduled
  jobs, `run_at`, attempts, a lease (`locked_until`) and the last error. Due jobs are claimed with
  `FOR UPDATE SKIP LOCKED` in a short transaction that sets the lease, so each runs on one instance, and nothing
  holds a database session or an advisory lock while a feed is read (PgBouncer-safe, plan §12.1). A claim returns
  the lease it set, and the writes that finish a job (complete, drop, reschedule, retry) only apply while the row
  still has that lease, so an instance whose lease ran out can't undo the work of the one that claimed the job after
  it. A job that throws is retried with backoff (attempts² minutes, at most an hour); after 10 attempts it is dropped
  with an error logged, except a daily sync, which is rescheduled to the next UTC midnight with its key and last
  error, so its key stays taken for the day; at midnight it is past its day and dropped without running.
- **The worker** is a hosted service in the server (`Versioneer:Feeds:Worker:Enabled`, default on;
  `Versioneer:Feeds:Worker:PollSeconds`, default 10). It claims up to 10 due jobs per round with a 5-minute lease.
  Every instance runs it; the queue keeps them apart. Time comes from the database clock. Each job runs with a
  deadline 30 seconds short of its lease; a job that reaches it has failed and is retried, so it never runs on after
  its lease has run out.
- **Post-allocation checks**: a stable allocation (`next` or `record`) of a package with an expected feed for its
  stage enqueues a `check` job in the same transaction, due 1 minute later. A check reads the applicable feeds
  (through the guard), records what they have as observations, and marks the allocation `seen` as soon as one has
  the version. Otherwise it is due again at 5 min, 15 min, 1 h, 6 h and 24 h after the allocation; after the 24-hour
  check it is a `gap` if a feed could be read, or `unknown` if none could. A feed the guard refuses or that wants
  credentials can never be read: when every applicable feed is like that, the allocation is `unknown` at once.
- **The daily sync**: every package with expected feeds gets one `sync` job per UTC day (key `sync:<package>:<date>`,
  due at a time spread over the day by package), so two instances never schedule it twice. A sync reads every
  expected feed, records new versions and state changes (versions pushed outside Versioneer then count for the
  counter), and marks allocations that are now on a feed `seen`, a `gap` included (plan §4). It doesn't move the
  current line. `POST /v1/packages/{ecosystem}/{name}/feeds:sync` runs one at once and answers what it found (admin).
- **Import on package creation**: a package created with default expected feeds gets, in the same transaction and
  before any feed is read, a `sync` job with the key `import:<package>`, due at once. While that job exists, every
  `next` and `record` of the package runs the sync first, so no version can be one the registry already has, whichever
  request or instance comes first. Several requests may run it at once (its writes are idempotent). The sync runs
  within the feed timeout on its own deadline, not the request's, so a client that disconnects doesn't stop it half
  way; once one succeeds, the job is deleted. If the feeds can't be read in time, the allocation goes ahead (the
  counter is still safe for versions Versioneer handed out) and the job stays, for the worker or the next request.
  The worker runs it like a sync and deletes it when done; after 10 failed attempts it is dropped like other jobs
  that aren't daily syncs, and the daily sync takes over.
- **Lookup vocabulary**: `GET …/versions/{version}` answers 404 `VersionNotFound` for a version Versioneer has never
  seen, instead of a status `unknown`, which now only means "on no feed that could be read".

## Consequences

- Statuses work: `vnr status`, `GET …/versions?status=gap` and `latest?status=seen` show what the feeds say.
- A package whose feeds can't be read stays `allocated` until its checks end, then `unknown`; re-bumps of such a
  package follow the 24-hour rule until a stable version of it has been seen on an expected feed (plan §3.3).
- Self-hosted instances with private feeds need feed credentials (still to come) or `vnr import` for statuses.
