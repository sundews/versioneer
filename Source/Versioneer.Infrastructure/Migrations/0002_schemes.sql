-- Phase 2: versioning schemes (ADR 0010), private packages, and who asked for each allocation.

alter table packages add column scheme text null;                     -- 'three-part', 'four-part', 'calendar:YYYY.MM.N'
alter table packages add column is_private boolean not null default false;
alter table allocations add column actor text null;                   -- deploy key, trust policy or admin
