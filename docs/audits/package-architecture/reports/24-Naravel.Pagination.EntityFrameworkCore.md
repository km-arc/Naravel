# Review Report — Naravel.Pagination.EntityFrameworkCore

## Review metadata

- Package ID: `Naravel.Pagination.EntityFrameworkCore`.
- Source project: `src/Naravel.Pagination.EntityFrameworkCore/Naravel.Pagination.EntityFrameworkCore.csproj`.
- Source-review baseline: `main` at `198b36f9e2753ccfb68354a02480cdc25e7eabc7`; this audit branch contains that commit.
- Review date: 2026-11-09.
- Reviewer mode: principal-architect source and contract review; independent second review NOT RUN.
- Status: PGE implementation passed CI on its implementation commit; a later PR workflow failed on the separate Memcached expiry check tracked under AV-008; PGE-001 remains open. <!-- check:allow-count -->
- Files inspected: `CursorKeys.cs`, `PaginationQueryableExtensions.cs`, EF project references, `CursorPagingTests`, `OffsetPagingTests`, NuGet README and pagination guide..
- Dependencies: EF Core Relational and `Naravel.Pagination`..
- Verification performed: source-to-contract tracing and inspection of the listed tests and documentation.
- Verification NOT RUN: full-solution build/test locally, local live-provider execution, and mutation testing.
- Follow-up local verification: `dotnet test tests/Naravel.Pagination.EntityFrameworkCore.Tests/Naravel.Pagination.EntityFrameworkCore.Tests.csproj` passed (all discovered tests).
- PR verification: all checks passed on implementation commit in [CI run #49235367480](https://github.com/km-arc/Naravel/actions/runs/49235367480), including `ci-ok`; [CodeQL run #49235363713](https://github.com/km-arc/Naravel/actions/runs/49235363713) passed. Later evidence-only commit run [#49236237558](https://github.com/km-arc/Naravel/actions/runs/49236237558) failed in Cache provider integration on the Memcached one-second-expiry check tracked under AV-008. PR #391 is not merged. <!-- check:allow-count -->

## Executive assessment

The adapter builds offset and keyset (cursor) pages from EF Core queries. It preserves filters, enforces ordering for offset pages, binds cursor values, validates cursor text and supports compound keys. The approved remediation rejects nullable CLR key types and member paths when `By`/`Then` declares them. EF model optionality applied to a CLR-nonnullable member is unavailable at declaration time, so the existing runtime guard remains for null page-boundary values. The PGE implementation passed its full CI run; a later PR run failed on AV-008's Memcached real-server expiry test. PGE-001 remains open pending merge.

## Package and dependency map

- Extensions: `PaginateAsync`, `SimplePaginateAsync`, `CursorPaginateAsync`.
- Key declaration: `CursorKeys<T>.By/Then`.
- Result DTOs come from `Naravel.Pagination`.
- No provider-specific source dependency.

## Findings


### [P2] PGE-001 — Nullable cursor keys can make later pages skip rows

- Remediation state: IMPLEMENTED LOCALLY; OPEN PENDING CI.
- Evidence status: BASELINE REGRESSION REPRODUCED BY TESTS; implementation test project and CI [run #49235367480](https://github.com/km-arc/Naravel/actions/runs/49235367480) passed; CodeQL [run #49235363713](https://github.com/km-arc/Naravel/actions/runs/49235363713) passed. Later [run #49236237558](https://github.com/km-arc/Naravel/actions/runs/49236237558) failed on AV-008's Memcached real-server expiry test; merge pending. <!-- check:allow-count -->
- Exact source evidence: `CursorKey<T,TKey>` now rejects nullable value types and nullable members in the declared path before query execution. `PaginationQueryableExtensions.After` still uses ordinary equality and greater/less comparisons and has no null-rank rule. The runtime encoder continues to reject a null boundary value, including EF optionality configured on a CLR-nonnullable member.
- Affected API/configuration: `CursorPaginateAsync` with nullable `By` or `Then` keys.
- User impact: Some database sort orders put null rows after non-null rows. A later-page predicate such as `Score > @cursorScore` does not match SQL NULL, so the feed can look finished while null rows remain.
- Trigger/example: Rows have normal scores followed by null scores. The cursor reaches the final non-null score and the next query filters with a greater-than expression.
- Why this proves the concern: SQL comparisons with NULL do not evaluate as true. The generated predicate contains no separate branch to include null rows.
- Regression coverage: nullable value-type `By` and nullable reference-type `Then` keys fail at declaration; an EF-optional CLR-nonnullable column retains runtime boundary protection; the non-nullable cursor walk remains covered.
- Owner decision: reject nullable CLR key types and member paths at declaration with a property-specific `NotSupportedException`. Do not implement portable null ordering or add an option. EF model nullability is unavailable at declaration time; document this limitation and retain the runtime boundary guard.

#### Plain-language explanation

**In everyday words:** The cursor asks for rows after a value. A database may not consider NULL greater than or equal to any value, so rows whose key is NULL can be skipped.

**A realistic example:** A feed is sorted by optional score. All scored rows are shown first, then rows without a score. After the last scored row the query asks for a score greater than that value; the NULL rows do not match and the feed stops early.

**What changed:** `CursorKey<T,TKey>` rejects nullable CLR key types and member paths when declared. It does not inspect EF model metadata. `PaginationQueryableExtensions.After` still has no explicit null-rank rule, so nullable keys must not reach it; the runtime boundary guard remains for EF optionality configured on CLR-nonnullable members.

**Why that proves the concern:** SQL comparisons with NULL do not evaluate as true. The generated predicate contains no separate branch to include null rows.

**What is not yet proven:** the fix has not yet been merged to main. A later PR workflow failed because the separate Memcached expiry check tracked under AV-008 failed; PGE-001 remains open pending owner merge. <!-- check:allow-count -->

**Approved correction:** Reject nullable CLR key types and member paths at declaration; do not define portable null ordering. EF model optionality configured for a CLR-nonnullable property remains protected by the runtime boundary guard.

**How we proved the fix in this PR:** CI [run #49235367480](https://github.com/km-arc/Naravel/actions/runs/49235367480) passed the nullable value-type and reference-type declaration regressions, the EF-optional runtime null-boundary regression, and existing non-nullable cursor paging tests. The later workflow failure is in the unrelated Memcached expiry check tracked under AV-008; its one-second expiry result was false after about 0.9 seconds. Keep the finding open until the owner merges PR #391. <!-- check:allow-count -->


## Test assessment

- Existing tests inspected: `CursorPagingTests` and `OffsetPagingTests`.
- Coverage seen in source: forward/backward walks, tie-breakers, descending and mixed-order keys, inserts, invalid cursors, null at a SQLite page edge, nullable declaration rejection, page limits and ordered offset queries.
- Gaps: merge to main; no all-provider null ordering contract is intended.
- Tests run: the new nullable declaration regressions failed against the baseline as expected; `dotnet test tests/Naravel.Pagination.EntityFrameworkCore.Tests/Naravel.Pagination.EntityFrameworkCore.Tests.csproj` passed after the change.
- Build/restore: the test command restored/built the affected projects successfully; full solution build/test NOT RUN locally. The implementation commit's PR CI passed.
- External service/provider integration: NOT RUN locally. PR CI ran provider integration and the Memcached expiry check tracked under AV-008 failed in [run #49236237558](https://github.com/km-arc/Naravel/actions/runs/49236237558). <!-- check:allow-count -->
- Mutation testing: NOT RUN.
- Independent review: NOT RUN.

## Documentation and packaging assessment

The guide and package page now state the nullable CLR-key declaration rule, the limitation that EF model optionality is not inspectable at declaration time, and the retained runtime guard for null boundary values.

## Risk summary and next action

- P2: PGE-001.
- P0 / P1 / P3 / OBS / DOC: none recorded.

Next step: owner merge of PR #391 when its required checks are green; disposition the separate AV-008 failure independently. No all-provider null-ordering claim is made; nullable CLR keys are rejected by contract.

## Plain-language explanation

This package adds database paging to EF Core. The focused tests and implementation-commit PR CI passed; a later workflow failed on the unrelated Memcached expiry check. The change is not merged and cross-provider pagination execution was not run, so the finding remains open.
