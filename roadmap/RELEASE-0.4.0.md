# RELEASE-0.4.0 Pre-release Audit Status

Owner action only. This document does not authorize or execute any version, tag or publish operation.

## Scope and R36 closure

- [x] Confirm the current main baseline contains the R36 changes; see the authoritative stage table in `ROADMAP.md`.
- [x] Confirm the roadmap's `NEXT` pointer is updated; `ROADMAP.md` is authoritative.
- [x] Confirm no temporary diagnostic job, artificial delay, negative-control wrapper or draft-only CI workaround remains; the temporary cache-renewal repetition job ran on the draft PR and was removed.
- [ ] Owner action: finalize and merge the draft PR only after review.

## CHANGELOG and migration

- [x] Review the 0.4.0 `CHANGELOG.md` `BREAKING CHANGES` entries.
- [x] Cross-check the PDR-027 breaking changes against CHANGELOG and `docs/migration/0.3-to-0.4.md`.
- [x] Add before/after migration examples for the changed APIs and behaviors.
- [x] Confirm every breaking item has an owner decision or PDR reference.
- [x] Review fixed and changed sections for accuracy against current source and tests.

## Open audit observations

- [ ] The cause of the historical Memcached counter TTL assertion failure (CI run `47629884661`) remains unproven. R36.2 disables Memcached counter operations for 0.4.0, so the release does not rely on that behavior.

## Version and packages

- [ ] Run a release-owner review of `Directory.Build.props` and central package metadata.
- [ ] Bump the lock-step `VersionPrefix` only after Owner approval.
- [ ] Move 0.4.0 `PublicAPI.Unshipped.txt` entries to `PublicAPI.Shipped.txt` only during the release change.
- [x] Pack all packages and verify package readmes, icons, metadata and consumer smoke.
- [x] Verify packed NuGet package names, shared versions and dependency versions.
- [x] Run the solution vulnerability audit, including transitive dependencies.

## CI and Git

- [ ] Re-run full CI on the release merge commit; this audit branch is not merged.
- [x] Require Ubuntu, Windows, macOS, Provider integration, Database, mutation, template, service-image and `ci-ok` jobs to pass on the audit head. The PR CI passed on retry; the database matrix also passed in a manual full-CI run because the PR path filter skipped it.
- [x] Require no service-backed suite skips in CI; the provider integration suites passed without skips.
- [x] Run `python roadmap/check.py`, `python .github/scripts/check-doc-names.py`, and `git diff --check` after final edits.
- [x] Run the temporary cache-renewal repetition job in CI, then remove that job and verify it is absent from the final diff.
- [ ] Create the release tag only by explicit Owner action.
- [ ] Publish packages only after the tag and release checks pass.
