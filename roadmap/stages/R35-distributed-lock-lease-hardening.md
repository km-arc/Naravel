# R35 — Distributed lock and lease hardening

Parity section: `R35` in [../PARITY-MATRIX.md](../PARITY-MATRIX.md).
Gate: PDR-026 approved (deps live in the ROADMAP table only)
Read: `AGENTS.md`, `ROADMAP.md`, `roadmap/PARITY-MATRIX.md`, `roadmap/STAGE-TEMPLATE.md`, `docs/pdr/en/PDR-026-distributed-lock-lease-hardening.md`, `docs/audits/package-architecture/OWNER-DECISIONS.md`, `roadmap/AUDIT.md`, Cache and Memcached source projects and tests, scheduler source and tests, relevant public API baselines, `docs/en/cache.md`, `docs/en/queue-coordination.md`, `docs/en/scheduling.md`, `docs/en/broadcasting.md`, `docs/en/alternatives.md`, `docs/en/modules.md`, `docs/en/laravel-parity.md`, `docs/nuget/Naravel.Cache.Memcached.md`, `docs/nuget/Naravel.Cache.md`, `docs/nuget/Naravel.Scheduling.md`, `docs/nuget/Naravel.Broadcasting.md`, `docs/pdr/en/PDR-007-cache-port.md`, `docs/pdr/en/PDR-017-console-and-scheduling.md`, `docs/pdr/en/PDR-007a-rate-limiter.md`, `PROGRESS.md`, `README.md`, `src/Naravel.Cache.Memcached/Naravel.Cache.Memcached.csproj`, `CHANGELOG.md`
Touch: `src/Naravel.Cache.Memcached/**`, `src/Naravel.Cache.Memcached/Naravel.Cache.Memcached.csproj`, `tests/Naravel.Cache.Tests/**`, `src/Naravel.Cache/**`, `src/Naravel.Scheduling/**`, `tests/Naravel.Scheduling.Tests/**`, `src/Naravel.Broadcasting/**`, `tests/Naravel.Broadcasting.Tests/**`, `tests/Naravel.Queue.Coordination.Tests/**`, affected `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt` files, `docs/en/cache.md`, `docs/en/queue-coordination.md`, `docs/en/scheduling.md`, `docs/en/broadcasting.md`, `docs/en/alternatives.md`, `docs/en/modules.md`, `docs/en/laravel-parity.md`, `docs/en/redis.md`, `docs/nuget/Naravel.Cache.Memcached.md`, `docs/nuget/Naravel.Cache.md`, `docs/nuget/Naravel.Cache.Redis.md`, `docs/nuget/Naravel.Queue.Coordination.md`, `docs/nuget/Naravel.Scheduling.md`, `docs/nuget/Naravel.Redis.md`, `docs/pdr/en/PDR-026-distributed-lock-lease-hardening.md`, `docs/pdr/en/PDR-007-cache-port.md`, `docs/pdr/en/PDR-010-redis-shared-connections.md`, `docs/pdr/en/PDR-012b-queue-coordination-middleware.md`, `docs/pdr/en/PDR-017-console-and-scheduling.md`, `docs/pdr/en/PDR-007a-rate-limiter.md`, `PROGRESS.md`, `README.md`, `CHANGELOG.md`, `docs/audits/package-architecture/OWNER-DECISIONS.md`, `roadmap/AUDIT.md`, `roadmap/PARITY-MATRIX.md`, `docs/audits/package-architecture/FINDINGS.md`, `docs/audits/package-architecture/ARCHITECTURE-VETOES.md`, `docs/audits/package-architecture/reports/02-Naravel.Cache.md`, `docs/audits/package-architecture/reports/05-Naravel.Cache.Memcached.md`, `docs/audits/package-architecture/reports/13-Naravel.Queue.Coordination.md`, `docs/audits/package-architecture/reports/36-Naravel.Scheduling.md`
Out of scope: fencing-token implementation (requires a separate PDR for protected-resource enforcement); changing the shipped `ICacheLock` contract; removing Memcached cache-store support; unrelated cache, queue or scheduler redesign.
Decisions: PDR-026; AD-002 as superseded for Memcached; OD-09.

## Tasks
- [x] **R35.T01 — Inventory and remove Memcached locking (PDR-026.1):** search all tracked source, tests, API baselines, docs and samples; remove the `MemcachedLock` implementation, its registration and its public API entries while preserving Memcached cache-store registration. **Accept:** no source or API reference to `MemcachedLock` remains; tests prove Memcached configures cache only and no lock fallback is registered.
- [x] **R35.T02 — Lease state-machine review and regression tests (PDR-026.3):** review renewal scheduling, deadline races, hung/late provider completions, cancellation, lost-token signaling, MaxHold and disposal/release failures; add deterministic tests for uncovered cases without weakening existing tests. **Accept:** each identified state transition and failure path has a named regression test, and tests fail under representative stale-renewal/deadline mutations.
- [x] **R35.T03 — Verify scheduler overlap lease integration (AD-002 step 4b):** review the existing scheduler lease integration and its Redis provider tests; fix only evidence-backed defects within this stage, preserving cancellation and never claiming that non-cooperative work is stopped. **Accept:** scripted-clock tests cover renewal during long work, expiry/loss, cancellation, shutdown and release; two scheduler instances sharing Redis cannot both hold the same live lease in the provider CI job. Added a scripted-clock regression for an expired fixed overlap lease. The focused `SchedulerOverlapLeaseTests` suite passed locally. Main CI [run `46415126843`](https://github.com/km-arc/Naravel/actions/runs/46415126843), on `main` commit `3107dfb751ede678dabefaf89153c02da1c98dd8`, passed the Provider integration tests job, Scheduling integration tests step and required cross-instance Redis/scheduler test gate.
- [x] **R35.T04 — Public contract and documentation correction (PDR-026.2, .4, .5):** document supported lock providers, renewal capabilities, cooperative cancellation, MaxHold, Memcached's cache-only status, and absence of fencing. Update affected package pages and examples against source/tests. **Accept:** no maintained document claims Memcached locking or fencing; all examples compile or are explicitly illustrative. The owner-approved AV-002 Option A release disposition and post-0.3.0 fencing deferral are recorded in the guides, PDR-026, all four affected NuGet pages, `CHANGELOG.md`, `OWNER-DECISIONS.md`, and `roadmap/AUDIT.md`.
- [x] **R35.T05 — Breaking-change and decision records:** supersede the Memcached portion of AD-002 without erasing its history; record the owner decision and open fencing limitation in `OWNER-DECISIONS.md` and `roadmap/AUDIT.md`; add the removal to `CHANGELOG.md`. **Accept:** the public API removal and its pre-1.0 compatibility rationale are explicit and cross-linked.
- [ ] **R35.T06 — Fresh-session review, mutation testing and closure:** obtain a review in a fresh session of the concurrency-critical diff, run suitable mutation tests, search inbound links before/after doc edits, run `/usr/bin/python3 roadmap/check.py` and full solution verification. **Accept:** review findings are resolved or recorded; mutation results and every command not run are stated honestly; CI is green before the stage is marked done.

## 0.3.0 owner release decisions

On 2026-12-01 the owner approved AV-002 Option A as a non-blocking 0.3.0 release disposition, contingent on highlighting the cooperative/non-fencing limitation in the release notes. AD-002 step 5 remains a post-0.3.0 milestone. The owner deferred AD-005, AD-007, AD-008 and AD-021 remediation until after 0.3.0 with no blocking impact; QCO-001 remains DECIDED, NOT IMPLEMENTED. The current limits and deferrals are recorded in `CHANGELOG.md`, `OWNER-DECISIONS.md`, the relevant accepted PDRs, the architecture finding/veto records and the affected user-facing docs. The owner also approved promoting 39 public API entries: Cache 32, Cache.Redis 3, Queue 2, Queue.Database 1 and Queue.Redis 1. This approval does not authorize a version bump, tag or publish. R35.T06 remains open.

## R35.T03 verification

The local scripted-clock suite, including `An_expired_fixed_overlap_lease_cancels_the_running_task_and_releases_its_token`, passed with `dotnet test tests\Naravel.Scheduling.Tests\Naravel.Scheduling.Tests.csproj -c Release --no-restore --filter "FullyQualifiedName~SchedulerOverlapLeaseTests"`. The local environment has no `NARAVEL_TEST_REDIS`, Docker, or Redis server, so the Redis-backed integration tests were not run locally. Main CI run `46415126843` was on `main` commit `3107dfb751ede678dabefaf89153c02da1c98dd8`; its Provider integration tests job, Scheduling integration tests step, and `Require cross-instance Redis coordination and scheduler tests` gate succeeded. The gate requires both `SchedulerRedisOverlapTests` to have `Passed` TRX outcomes, including the two-instance live-lease renewal/exclusion test.

## R35.T02 mutation evidence

Updated run at HEAD `7a4925411c430f5b1130a3e4c2d45ee790021ecb` in `tests\Naravel.Cache.Tests`, with the T02 regression tests in the working tree. Stryker version: 5.2.0.

Exact command: `dotnet tool run dotnet-stryker --config-file stryker-config.json --target-framework net10.0 --diag --log-to-file --output ..\..\TestResults\Mutation\Cache`

Configured scope: `**/CacheLockLease.cs`, `**/CacheLockLeaseOptions.cs`, and `**/CacheLockExtensions.cs{9417..11559}`; filter `FullyQualifiedName~CacheLockLeaseTests`; Standard mutation level.

Result: 76.98%; 853 mutants created, 131 tested (102 killed, 24 survived, 5 timed out), and 8 NoCoverage. The 722 skipped mutants include the NoCoverage set and were excluded by Stryker's compile-error, block, method, and mutation filters. Raw report: `TestResults\Mutation\Cache\reports\mutation-report.json` (local generated output; not committed). <!-- check:allow-count -->

The added regressions cover provider cancellation at both sides of the deadline race, synchronous provider exceptions preserved as the inner error when the lease later expires, exact fixed-lease MaxHold loss, and zero/negative remaining renewal delay. Existing tests cover false refresh results, earlier provider-error preservation, refresh retry, disposal during a pending refresh, and late completion after lease loss. The focused `CacheLockLeaseTests` run passed.

Killed boundary mutants include `IsLost` line 76 (`Elapsed() < leaseEnd`), `RenewAsync` line 178 (`now >= leaseEnd`), and `RefreshOnceAsync` line 288 (`Elapsed() >= confirmedLeaseEnd`); MaxHold-boundary/cap and renewal-error-reset cases also remain killed.

Survived mutants (all in `src/Naravel.Cache/CacheLockLease.cs`):

- `IsLost` getter: line 77, a constant-condition mutation that always selects the MaxHold reason.
- `DisposeCoreAsync`: line 132, statement removal.
- `RenewAsync`: line 174 (statement removal); line 181 (constant-condition renewal-failure reason); line 182 (statement removal); line 186 (`leaseEnd > _maxHoldEnd` and `_refreshable is null && leaseEnd >= _maxHoldEnd`); line 189 (statement removal).
- `RefreshOnceAsync`: lines 236, 253, 259 (statement removal, constant-condition reason, and `confirmedLeaseEnd > _maxHoldEnd`), 262, 278, 279, 290 (statement removal, constant-condition reason, and `confirmedLeaseEnd > _maxHoldEnd`), 299 and 318 (statement removals).
- `ObserveLateRefresh`: line 339, `completed.IsFaulted` negation; line 340, statement.
- `DelayUntilAsync`: line 351, `wait < TimeSpan.Zero`.

NoCoverage mutants (all in `src/Naravel.Cache/CacheLockLease.cs`):

- `IsLost` getter, line 77: two constant-condition reason mutations and `_renewalError is null`.
- `RenewAsync`, lines 211 and 212: one statement mutation each.
- `RefreshOnceAsync`, lines 230, 255 and 309: one statement mutation each.

Timed-out mutants, all in `src/Naravel.Cache/CacheLockLease.cs`: `DisposeCoreAsync` line 124 (statement); `RefreshOnceAsync` line 263 (statement); `CancelSafely` line 326 (statement); and `DelayUntilAsync` line 351 (negation and equality).

Review record: the original T02 review's run/session identity was not retained. A fresh code-review subagent (`lease-tests-review`, run `83f3e59e-be32-4018-a3d0-eb4fcc7b587e`) later identified that the synchronous provider-error test stopped before deadline loss; after the test was extended to assert the loss reason and exact inner exception at the deadline, the reviewer confirmed the gap was closed and the timer sequencing was deterministic. T06 remains open because the stage still has outstanding tasks and closure evidence.


Remaining mutation gaps are recorded, not treated as missing contract tests by default: statement removals require a demonstrable observable behavior before adding assertions; the reason-condition survivors need only be tested where the corresponding lease state is reachable and externally distinguishable. No tests were added solely to improve the score.

## Exit evidence

Record the implementation PR(s), fresh-session review, mutation results, and green CI run(s) in the `ROADMAP.md` status cell. State explicitly that fencing is not implemented and why. Do not mark the stage done while any task or required verification remains open.
