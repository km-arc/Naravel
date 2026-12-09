# RELEASE-0.4.0 Release Commit Status

Release commit preparation is in progress on `release/0.4.0`. This branch is not merged. No tag or package publication has been created.

## Main baseline and audit

- [x] Fetch and fast-forward local `main` to `fbe7d92`; the R36 changes and audit PR #371 are in the baseline.
- [x] Verify CI on main head `fbe7d92` in run `48238785090`; platform, provider, database, mutation, template, service-image and `ci-ok` jobs passed. The tag-only publish job was skipped.
- [x] Confirm the roadmap's `NEXT` pointer is updated; `ROADMAP.md` is authoritative.
- [x] Confirm the temporary cache-renewal repetition job and other draft-only CI workarounds are absent from the final branch.

## CHANGELOG and migration

- [x] Review the 0.4.0 `CHANGELOG.md` `BREAKING CHANGES` entries.
- [x] Cross-check the PDR-027 breaking changes against CHANGELOG and `docs/migration/0.3-to-0.4.md`.
- [x] Add before/after migration examples for the changed APIs and behaviors.
- [x] Confirm every breaking item has an owner decision or PDR reference.
- [x] Review fixed and changed sections for accuracy against current source and tests.
- [x] Date the release notes `2026-12-09`, the release commit preparation date.

## Public API baseline

- [x] Confirm all 36 `PublicAPI.Unshipped.txt` files are empty and `python .github/scripts/check-api-shipped.py` passes.
- [x] Review the baseline delta since `v0.3.0`: 13 shipped-baseline files, with 160 added and 56 removed API entries. The removals represent the PDR-027 compatibility changes: asynchronous Redis connection access, the renewed Cache lock lease contract and removed legacy lock APIs, the Aerx Memcached constructor, changed Database enqueue registration, delivery-aware Queue completion and owner-token changes, and constructor changes for injected `TimeProvider`. The new and changed Queue batch, size and quarantine APIs are represented in the shipped baseline as additions.
- [x] Confirm no unshipped API entries need moving in this release commit; the 0.4.0 baseline is already present on main.

## Open audit observations

- [ ] The cause of the historical Memcached counter TTL assertion failure (CI run `47629884661`) remains unproven. R36.2 disables Memcached counter operations for 0.4.0, so the release does not rely on that behavior.

## Version and packages

- [x] Review the lock-step version configuration and central package metadata; `Directory.Build.props` already sets `VersionPrefix` to `0.4.0`.
- [x] Verify the template's `NaravelVersion` default is `0.4.0` and its package references use the shared placeholder.
- [x] Verify no stale `0.3.0` package-version pin remains; update the published-package smoke examples to 0.4.0, retaining historical changelog and migration references.
- [x] Confirm the 0.4.0 PublicAPI baseline is shipped and no entries need moving.
- [x] Pack all packages and verify package readmes, icons, metadata and consumer smoke.
- [x] Verify packed NuGet package names, shared versions and dependency versions.
- [x] Run the solution vulnerability audit, including transitive dependencies.
- [x] Run Release restore, build and tests, plus packed-template smoke against local packages. All executed tests passed; service-backed tests are skipped locally without configured Redis, Memcached, RabbitMQ, Kafka and SQL Server/PostgreSQL/MySQL services.

## CI and Git

- [x] Run and verify PR CI for this release branch: CI run `48243259791` and analysis run `48243256607` passed, including service-backed CI jobs.
- [ ] Re-run full CI on the eventual release merge commit.
- [x] Require no service-backed suite skips in the prior audit CI; the provider integration suites passed without skips.
- [x] Run `python roadmap/check.py`, `python .github/scripts/check-doc-names.py`, and `git diff --check` after release-commit edits.
- [x] Run the temporary cache-renewal repetition job in CI, then remove that job and verify it is absent from the final diff.
- [x] Verify the NuGet publish job in `.github/workflows/ci.yml` is gated to a `push` event on `refs/tags/v*`, after all required CI gates, with `check-tag-version.py` enforcing the exact package version.
- [ ] Owner action: verify `NUGET_USER` is configured as a variable for the `nuget-release` environment, required reviewers are configured there, and NuGet.org Trusted Publishing accepts this repository's OIDC identity. The workflow uses `id-token: write`; it does not require a stored API-key secret.
- [ ] Owner action: review and merge the draft release PR.
- [ ] Owner action: create tag `v0.4.0` only after the release commit is merged and CI is green.
- [ ] Owner action: publish packages only through the gated version-tag workflow.
