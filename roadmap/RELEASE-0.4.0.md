# RELEASE-0.4.0 Checklist (not executed)

Owner action only. This document does not authorize or execute any version, tag or publish operation.

## Scope and R36 closure

- [ ] Confirm R36.1 through R36.4 are merged in the final release baseline.
- [ ] Confirm R36.4 is recorded as complete in the ROADMAP status table and that `NEXT` is updated as required.
- [ ] Confirm no temporary diagnostic job, artificial delay, negative-control wrapper or draft-only CI workaround remains.
- [ ] Confirm the final PR is no longer draft and is merged only by the Owner.

## CHANGELOG and migration

- [ ] Review every entry under `CHANGELOG.md` `Unreleased` `BREAKING CHANGES`.
- [ ] Cross-check R36.1–R36.4 breaking changes against PDR-027, CHANGELOG and `docs/migration/0.3-to-0.4.md`.
- [ ] Confirm all removed APIs, changed signatures, constructor changes, schema changes and behavior changes are migration-guide-complete.
- [ ] Confirm every breaking item has an owner decision or PDR reference.
- [ ] Review fixed and changed sections for accuracy against the merge diff.

## Version and packages

- [ ] Run a release-owner review of `Directory.Build.props` and central package metadata.
- [ ] Bump the lock-step `VersionPrefix` only after Owner approval.
- [ ] Move 0.4.0 `PublicAPI.Unshipped.txt` entries to `PublicAPI.Shipped.txt` only during the release change.
- [ ] Pack all packages and verify package readmes, icons and consumer smoke.
- [ ] Verify NuGet package names and dependency versions.

## CI and Git

- [ ] Re-run full CI on the release merge commit.
- [ ] Require Ubuntu, Windows, macOS, Provider integration, Database, mutation, template, service-image and `ci-ok` jobs to pass.
- [ ] Require no service-backed suite skips.
- [ ] Run `python roadmap/check.py`, `python .github/scripts/check-doc-names.py`, and `git diff --check`.
- [ ] Create the release tag only by explicit Owner action.
- [ ] Publish packages only after the tag and release checks pass.
