# 0028. Releasing and deploying Versioneer from GitHub

Status: Accepted, 2026-12-20 (Kim asked for `=> publish` beside `=> release`).

## Context

Versioneer runs at https://versioneer.net on a Windows web host (ADR 0027), uploaded by hand. The other Sundew
repositories release with `=> release` in a commit message or by pushing the tag `release`. A server also has to be
deployed, and that is a separate decision from releasing.

## Decision

1. **The last commit message on main, or a tag, says what a build does:**

   | Message on main | Tag | Version | Deployed |
   |---|---|---|---|
   | `=> release + publish` | `release+publish` | stable | yes |
   | `=> release` | `release` | stable | no |
   | `=> publish` | `publish` | prerelease | yes |
   | none of these | | prerelease | no |

   `+` separates the actions, in any order. A release takes its bump after the word: `=> release minor`,
   `=> release major + publish`; without one it is the next patch, and so is a release by tag. The bump is said and not
   analysed: `sva` compares the public API of libraries, which Versioneer doesn't publish. An action with anything else
   beside it fails the build, rather than releasing what nobody meant. A tag works on any commit, and the build removes
   it so it can be pushed again.
   Messages on other branches and in pull requests do nothing: their builds are the stage `none`. Nor do they in a
   manual run, which builds a prerelease and can publish its image.
2. **Versioneer versions itself**, as the package `nuget/Versioneer.Tool`, with the `vnr` of the commit that is built.
   A release takes its lease from https://versioneer.net. A prerelease doesn't call the server, so `=> publish`
   repairs a broken one.
3. **A release is the image on GHCR** (tagged with the version and `latest`) **and the tag `v.X`.** When a job fails
   before the image is published, the reserved version is given back, and **Re-run all jobs** gets a new one (**Re-run
   failed jobs** stops with a message that says so); when publishing fails, re-running the failed jobs publishes the
   same version. `latest` only moves to a higher version.
4. **Deploying is the last job**, after every test of the server, and for a release after the tag. (The `vnr` packages
   aren't waited for: a release doesn't publish them.) `Source/Build/Deploy-Ftp.ps1` uploads over FTP with TLS and a
   checked certificate, only the files that changed since the last deployment, whose hashes it keeps in
   `App_Data/deployed.json`. The rest of `App_Data`, with the site's settings and keys, isn't touched.
   `app_offline.htm` stops the server while files change; `vnr` waits for it. The job then checks that the site runs the
   new version and reaches its database. Builds of `main` may overtake each other: one is skipped when the site already
   runs a later commit. A tag deploys any commit.

## Consequences

- Two repository secrets are needed: `DEPLOY_FTP_USERNAME` and `DEPLOY_FTP_PASSWORD`. The settings of the site never
  pass through GitHub.
- An upload that breaks off leaves the server stopped, since old and new files may not fit together. Re-running the job
  uploads everything and starts it.
- Database migrations only go forward, so deploying an older commit after one with a migration isn't a way back.

## Choices not yet confirmed by Kim

- The first release is 0.1.0.
- The `vnr` packages stay build artifacts for now: nothing is pushed to nuget.org.
- A prerelease publishes no image; a manual run of the workflow still can.
- `release/*` branches don't release by themselves, as they do in the other repositories; the tag works on them.
