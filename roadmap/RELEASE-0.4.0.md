# 0.4.0 Release Readiness Audit

Audit snapshot: 2026-12-12, latest main `b496f3475a1c51337b28c5586e343bc0087422a7`.
No tag, GitHub release, or package publication has been created. **Recommendation: NO-GO.**

## Status

| Category | Status | Evidence |
|---|---|---|
| Version and package versions | PASS | `VersionPrefix=0.4.0`; 36 source packages and the template pack produced 37 packages at `0.4.0`. |
| Restore and Release build | PASS | `dotnet restore Naravel.slnx`; `dotnet build Naravel.slnx -c Release --no-restore` completed with 0 warnings and 0 errors. |
| Tests | PASS | Final `dotnet test Naravel.slnx -c Release --no-build` full-suite rerun passed; local environment-gated service tests were skipped. The preceding full run had one transient failure in `CoordinationMiddlewareTests.WithoutOverlapping_can_drop_a_blocked_job_instead_of_releasing_it`; its targeted rerun and the subsequent full rerun passed. |
| Provider and database CI | PASS | Main CI run [#48982684872](https://github.com/km-arc/Naravel/actions/runs/48982684872): provider tests completed without failures or skipped service tests; MySQL, PostgreSQL, SQL Server, Ubuntu, Windows, macOS, template smoke, lease mutation and `ci-ok` passed. Code Quality run [#48982684205](https://github.com/km-arc/Naravel/actions/runs/48982684205) passed. |
| Public API shipped baseline | FAIL | `python .github/scripts/check-api-shipped.py` reports 20 Unshipped entries across seven projects: Cache 8, Cache.Redis 1, Queue 3, Queue.Database 3, Queue.File 1, Queue.Memory 3, Queue.Redis 1. Do not move these entries to Shipped without release approval. |
| Memcached sub-second TTL | FAIL / OPEN | The real-server test failed once on main (`a740466`, CI [#48981013402](https://github.com/km-arc/Naravel/actions/runs/48981013402)) because a 1-ms value was missing on its immediate read, then passed on later main runs [#48982118434](https://github.com/km-arc/Naravel/actions/runs/48982118434) and [#48982684872](https://github.com/km-arc/Naravel/actions/runs/48982684872). Treat as a live-server timing defect until fixed and reliably verified. |
| Formatting | FAIL | `dotnet format Naravel.slnx --verify-no-changes --no-restore` reports 69,126 diagnostics on this Windows checkout: 68,892 line-ending diagnostics (`core.autocrlf=true`, `.editorconfig` requires LF), plus whitespace, final-newline and import-order findings. |
| Package contents and metadata | PASS | Local pack checks passed for all 37 packages: README and nuspec metadata, release-version naming, MIT/repository metadata, no test assemblies, and no local-config/secret files in packages. The template intentionally contains test-source templates. |
| Consumer install and smoke | PASS | `consumer-smoke.py --local <pack-output>` installed all 36 source packages together, loaded each assembly, and passed the AOT smoke program with 0 warnings. |
| Vulnerability audit | PASS | `dotnet list Naravel.slnx package --vulnerable --include-transitive`: no vulnerable packages reported. |
| Release infrastructure | BLOCKED | `NUGET_USER` exists in `nuget-release`; no required reviewers are configured. NuGet.org Trusted Publishing/OIDC trust could not be verified without a release operation. |
| Repository hygiene | BLOCKED | No known credential-token/private-key pattern was detected, and the tracked root `.env.local` value is a placeholder, not a credential. The local config is nevertheless tracked and not ignored; remove it from version control or obtain an explicit owner decision before release. |

## Package verification

Commands run successfully:

- `python .github/scripts/check-package-versions.py`
- `python .github/scripts/check-publish-gates.py`
- `dotnet pack Naravel.slnx -c Release --no-build -o <temporary-directory>`
- `python .github/scripts/check-package-readmes.py <temporary-directory>`
- `python .github/scripts/check-package-metadata.py <temporary-directory>`
- `python .github/scripts/check-tag-version.py v0.4.0 <temporary-directory>`
- `python .github/scripts/consumer-smoke.py --local <temporary-directory>`
- `dotnet list Naravel.slnx package --vulnerable --include-transitive`

The 36 `.snupkg` files each contained a PDB with a SourceLink URL. No internal test assemblies or local credential/config files were present in the packages. The release-notes URL is structurally correct, but the `v0.4.0` GitHub release it names does not yet exist.

## Documentation and audit evidence

- [CHANGELOG.md](../CHANGELOG.md) contains the 0.4.0 notes; the `2026-12-09` date is the preparation date, not evidence of publication.
- [Migration guide](../docs/migration/0.3-to-0.4.md) now reflects generation-specific lease ownership and the no-counter-cleanup rule.
- [Architecture vetoes](../docs/audits/package-architecture/ARCHITECTURE-VETOES.md) keep AV-008 open because the real-server boundary has both a failure and subsequent passes.
- `python roadmap/check.py` and `python .github/scripts/check-doc-names.py` passed.

## Release controls and remaining actions

- The tag-only `Publish to NuGet` job was skipped on the main push; this is expected, but it does not verify publication or OIDC.
- No remote `release/0.4.0` branch or open release PR exists. Local `release/0.4.0` and `release/0.4.0-audit` refs are ancestors of current main.
- Resolve the 20 Unshipped API entries through the approved release process.
- Fix and repeat the Memcached live expiry-boundary test; do not close AV-008 based on a single passing run.
- Reconcile the formatting findings and the Windows line-ending configuration.
- Remove or explicitly approve the tracked `.env.local`; configure environment reviewers and verify NuGet.org OIDC trust.
- Re-run required CI on the intended release commit. Do not create a tag, publish packages, or create a release without explicit human approval.
