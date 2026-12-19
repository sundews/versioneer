-- The commit each version was built from, so the release base comes from Versioneer, not from tags (ADR 0021).

-- A full git object name in lower case: 40 hex digits for SHA-1, 64 for SHA-256. Null when the client didn't know it.
alter table allocations add column commit_sha text null;
alter table allocations add constraint allocations_commit_sha check (commit_sha ~ '^([0-9a-f]{40}|[0-9a-f]{64})$');
create index allocations_commit on allocations (package_id, commit_sha) where commit_sha is not null;

-- Imported versions keep the commit their source knows (git tags: the tagged commit), so they can be a release base too.
alter table observations add column commit_sha text null;
alter table observations add constraint observations_commit_sha check (commit_sha ~ '^([0-9a-f]{40}|[0-9a-f]{64})$');
create index observations_commit on observations (package_id, commit_sha) where commit_sha is not null;
