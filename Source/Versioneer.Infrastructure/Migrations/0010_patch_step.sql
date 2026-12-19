-- Patch steps and hotfixes (ADR 0023): a three-part package can count its ordinary patches in steps of 10 or 100,
-- which leaves the patches between two ordinary releases for hotfixes of the lower one (1.3.10, then 1.3.11 to 1.3.19).

-- The step of the ordinary patches; 1 counts as before. Only three-part packages may have more than 1.
alter table packages add column patch_step integer not null default 1;
alter table packages add constraint packages_patch_step check (patch_step in (1, 10, 100));

-- Whether the holder of a lease builds a hotfix of its release base: the next patch in the base's room.
alter table leases add column hotfix boolean not null default false;
