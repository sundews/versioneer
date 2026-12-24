# 0019. `vnr next` takes the stage from spt's stage file

Status: Accepted, 2026-12-14. Plan §5.4, §10.2. Extends ADR 0013.

Note (2026-12-20): `vnr next` is removed by ADR 0024 (decision 13). `vnr prepare` and `vnr conclude` read the stage
file as described here (`--stage-file`, which can't be combined with `--stage` or `--ref`); the prerelease options are
`vnr conclude`'s.

## Context

spt now selects the stage in a step of its own before restore (`spt stage`), because restore needs the stage's feeds,
and leaves the version to a later step: `vnr next` with Versioneer, `spt version` without it. `spt stage --stage-file`
writes what it selected to a JSON file (schema 1: `stage`, `versionStage`, `buildPromotion`, `isStable`, `prefix`,
`postfix`, the feeds and the stage's properties, never API keys). Matching the ref again in `vnr next` would keep two
sets of regexes in step, and spt's stage texts also decide build promotion, which `versioneer.yml` has no counterpart
for. spt decides stability by stage alone: `production` (version stage `prod` unless its stage text names another),
`local-stable` and `default-stable` are stable, every other stage is a prerelease. A build spt promotes is its
production stage (`buildPromotion: promoted`), so it is stable like any production build.

## Decision

- **`vnr next --stage-file <path>` takes the stage from the file instead of matching the ref.** It excludes `--stage`
  and `--ref` (an error if combined), and the "No stages" error doesn't apply. A blank `--stage` or `--ref` counts as
  not given, because CI templates expand an unset input to an empty string; a blank `--stage-file` is an error, not
  a fallback to matching the ref, which could pick another stage than the one restore used. The client still sends only the result
  of stage matching (plan §5.4); only the matching moved to spt.
- **`versioneer.yml` still owns the version settings.** The stage is the configured one named like the file's
  `versionStage`, else like its `stage`. Its prerelease format, `stable`, metadata and metadata format apply; its
  `prefix` and `postfix` win when set, else the file's (sanitized as matched groups are); its `match` isn't used. When
  spt's `isStable` disagrees with the configured stage, `versioneer.yml` wins and `vnr` says so.
- **Without a configured stage, the file's stage is used as it is**, named `versionStage` (else `stage`), stable when
  the file says so. A prerelease then needs `--prerelease-format`; the error names the stage and `versioneer.yml`.
  With `--prerelease-format` the stage is a prerelease anyway, so the file's `isStable` isn't needed.
- **The file is checked**: a missing or unreadable file, invalid JSON, a missing or other schema, or no stage name is a
  clear error. Unknown fields are ignored, so spt may add fields within schema 1. The file is read with
  source-generated JSON (Native AOT, ADR 0006).
- The overrides (`--prerelease-format`, `--prerelease-prefix`, `--prerelease-postfix`, `--metadata`,
  `--metadata-format`) apply afterwards, as with a matched stage.

## Consequences

- An spt workflow keeps one set of stage regexes, in spt; `versioneer.yml` needs only the stages whose prerelease
  format or metadata it sets.
- A promoted build comes out stable through `versioneer.yml`'s `prod` or `production` stage, like any production
  build. spt and `versioneer.yml` only disagree when `versioneer.yml` configures the stage spt selected the other way:
  `prod` or `production` with a prerelease format and no `stable: true`, or a prerelease stage such as `dev`, `ci`,
  `development` or `integration` with `stable: true`. Leave such a stage out of `versioneer.yml`, or align it, if spt
  should decide.
- A schema change in the stage file needs a matching `vnr`; schema 2 is refused, not guessed.
