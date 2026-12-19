-- Phase 2: imported versions keep their registry state and publish time (plan §4.1, ADR 0011).

alter table observations add column state text not null default 'listed';
alter table observations add column published_at timestamptz null;
alter table observations add constraint observations_state check (state in ('listed', 'unlisted', 'yanked', 'unpublished'));
