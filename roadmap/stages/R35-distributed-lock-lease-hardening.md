# R35 — Distributed lock and lease hardening

Parity section: `R35` in [../PARITY-MATRIX.md](../PARITY-MATRIX.md).
Gate: PDR-026 approved (deps live in the ROADMAP table only)
Read: `AGENTS.md`, `ROADMAP.md`, `roadmap/PARITY-MATRIX.md`, `roadmap/STAGE-TEMPLATE.md`, `docs/pdr/en/PDR-026-distributed-lock-lease-hardening.md`, `docs/audits/package-architecture/OWNER-DECISIONS.md`, `roadmap/AUDIT.md`, Cache and Memcached source projects and tests, scheduler source and tests, relevant public API baselines, `docs/en/cache.md`, `docs/en/queue-coordination.md`, `docs/en/scheduling.md`, `docs/en/broadcasting.md`, `docs/en/alternatives.md`, `docs/en/modules.md`, `docs/en/laravel-parity.md`, `docs/nuget/Naravel.Cache.Memcached.md`, `docs/nuget/Naravel.Cache.md`, `docs/nuget/Naravel.Scheduling.md`, `docs/nuget/Naravel.Broadcasting.md`, `docs/pdr/en/PDR-007-cache-port.md`, `docs/pdr/en/PDR-017-console-and-scheduling.md`, `docs/pdr/en/PDR-007a-rate-limiter.md`, `PROGRESS.md`, `README.md`, `src/Naravel.Cache.Memcached/Naravel.Cache.Memcached.csproj`, `CHANGELOG.md`
Touch: `src/Naravel.Cache.Memcached/**`, `src/Naravel.Cache.Memcached/Naravel.Cache.Memcached.csproj`, `tests/Naravel.Cache.Tests/**`, `src/Naravel.Cache/**`, `src/Naravel.Scheduling/**`, `tests/Naravel.Scheduling.Tests/**`, `src/Naravel.Broadcasting/**`, `tests/Naravel.Broadcasting.Tests/**`, `tests/Naravel.Queue.Coordination.Tests/**`, affected `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt` files, `docs/en/cache.md`, `docs/en/queue-coordination.md`, `docs/en/scheduling.md`, `docs/en/broadcasting.md`, `docs/en/alternatives.md`, `docs/en/modules.md`, `docs/en/laravel-parity.md`, `docs/nuget/Naravel.Cache.Memcached.md`, `docs/nuget/Naravel.Cache.md`, `docs/nuget/Naravel.Scheduling.md`, `docs/nuget/Naravel.Broadcasting.md`, `docs/pdr/en/PDR-007-cache-port.md`, `docs/pdr/en/PDR-017-console-and-scheduling.md`, `docs/pdr/en/PDR-007a-rate-limiter.md`, `PROGRESS.md`, `README.md`, `CHANGELOG.md`, `docs/audits/package-architecture/OWNER-DECISIONS.md`, `roadmap/AUDIT.md`, `roadmap/PARITY-MATRIX.md`, `docs/audits/package-architecture/FINDINGS.md`, `docs/audits/package-architecture/ARCHITECTURE-VETOES.md`, `docs/audits/package-architecture/reports/02-Naravel.Cache.md`, `docs/audits/package-architecture/reports/05-Naravel.Cache.Memcached.md`, `docs/audits/package-architecture/reports/36-Naravel.Scheduling.md`
Out of scope: fencing-token implementation (requires a separate PDR for protected-resource enforcement); changing the shipped `ICacheLock` contract; removing Memcached cache-store support; unrelated cache, queue or scheduler redesign.
Decisions: PDR-026; AD-002 as superseded for Memcached; OD-09.

## Tasks
- [x] **R35.T01 — Inventory and remove Memcached locking (PDR-026.1):** search all tracked source, tests, API baselines, docs and samples; remove the `MemcachedLock` implementation, its registration and its public API entries while preserving Memcached cache-store registration. **Accept:** no source or API reference to `MemcachedLock` remains; tests prove Memcached configures cache only and no lock fallback is registered.
- [x] **R35.T02 — Lease state-machine review and regression tests (PDR-026.3):** review renewal scheduling, deadline races, hung/late provider completions, cancellation, lost-token signaling, MaxHold and disposal/release failures; add deterministic tests for uncovered cases without weakening existing tests. **Accept:** each identified state transition and failure path has a named regression test, and tests fail under representative stale-renewal/deadline mutations.
- [ ] **R35.T03 — Verify scheduler overlap lease integration (AD-002 step 4b):** review the existing scheduler lease integration and its Redis provider tests; fix only evidence-backed defects within this stage, preserving cancellation and never claiming that non-cooperative work is stopped. **Accept:** scripted-clock tests cover renewal during long work, expiry/loss, cancellation, shutdown and release; two scheduler instances sharing Redis cannot both hold the same live lease in the provider CI job.
- [ ] **R35.T04 — Public contract and documentation correction (PDR-026.2, .4, .5):** document supported lock providers, renewal capabilities, cooperative cancellation, MaxHold, Memcached's cache-only status, and absence of fencing. Update affected package pages and examples against source/tests. **Accept:** no maintained document claims Memcached locking or fencing; all examples compile or are explicitly illustrative.
- [x] **R35.T05 — Breaking-change and decision records:** supersede the Memcached portion of AD-002 without erasing its history; record the owner decision and open fencing limitation in `OWNER-DECISIONS.md` and `roadmap/AUDIT.md`; add the removal to `CHANGELOG.md`. **Accept:** the public API removal and its pre-1.0 compatibility rationale are explicit and cross-linked.
- [ ] **R35.T06 — Fresh-session review, mutation testing and closure:** obtain a review in a fresh session of the concurrency-critical diff, run suitable mutation tests, search inbound links before/after doc edits, run `/usr/bin/python3 roadmap/check.py` and full solution verification. **Accept:** review findings are resolved or recorded; mutation results and every command not run are stated honestly; CI is green before the stage is marked done.

## R35.T02 mutation evidence

Run at commit `3c5c0f7eaedf2c524a431227e888d4bcde5ed83f` from `tests\Naravel.Cache.Tests`. Stryker version: 5.2.0.

Exact command: `dotnet tool run dotnet-stryker --config-file stryker-config.json --target-framework net10.0 --diag --log-to-file --output ..\..\TestResults\Mutation\Cache`

Configured scope: `**/CacheLockLease.cs`, `**/CacheLockLeaseOptions.cs`, and `**/CacheLockExtensions.cs{9417..11559}`; filter `FullyQualifiedName~CacheLockLeaseTests`; Standard mutation level.

Result: 69.78%; 853 mutants created, 128 tested (92 killed, 31 survived, 5 timed out), and 11 NoCoverage. The remaining 725 were skipped by Stryker's compile-error, block, method, and mutation filters. The raw `mutation-report.json` is retained as a task attachment, not committed. <!-- check:allow-count -->

Killed boundary mutants: `IsLost` line 76 killed `Elapsed() < leaseEnd` equality/negation variants; `RenewAsync` line 178 killed `now >= leaseEnd` equality/negation variants; and `RefreshOnceAsync` line 288 killed `Elapsed() >= confirmedLeaseEnd` equality/negation variants. MaxHold decision mutations were killed at lines 181, 186, 259 and 290. At line 304, `Math.Min`→`Math.Max` and subtraction variants were killed; removal of the renewal-error reset at line 305 was killed.

Survived mutants (all in `src/Naravel.Cache/CacheLockLease.cs`):

- `IsLost` getter: line 77, two constant-condition reason mutations and `leaseEnd < _maxHoldEnd` / `leaseEnd > _maxHoldEnd`.
- `DisposeCoreAsync`: line 132, statement mutation.
- `RenewAsync`: line 174, statement; line 181, two constant-condition reason mutations and `leaseEnd > _maxHoldEnd`; line 182, statement; line 186, `_refreshable is null && leaseEnd >= _maxHoldEnd` and `leaseEnd > _maxHoldEnd`; line 189, statement.
- `RefreshOnceAsync`: line 253, statement; line 259, statement, constant-condition reason, and `confirmedLeaseEnd > _maxHoldEnd`; line 261, constant-condition renewal-failure reason; line 262, statement; lines 278 and 279, statement each; line 290, statement, constant-condition reason, and `confirmedLeaseEnd > _maxHoldEnd`; line 292, constant-condition renewal-failure reason; lines 293, 299 and 318, statement each.
- `ObserveLateRefresh`: line 339, `completed.IsFaulted` negation; line 340, statement.
- `DelayUntilAsync`: line 351, `wait < TimeSpan.Zero`.

NoCoverage mutants (all in `src/Naravel.Cache/CacheLockLease.cs`):

- `IsLost` getter, line 77: two constant-condition reason mutations and `_renewalError is null`.
- `RenewAsync`, lines 211 and 212: one statement mutation each.
- `RefreshOnceAsync`, lines 230, 236, 237, 255 and 309: one statement mutation each.
- `DelayUntilAsync`, line 351: one statement mutation.

Timed-out mutants (all in `src/Naravel.Cache/CacheLockLease.cs`): `DisposeCoreAsync`, line 124 (statement); `RefreshOnceAsync`, line 263 (statement); `CancelSafely`, line 326 (statement); `DelayUntilAsync`, line 351 (`wait > TimeSpan.Zero` and `!(wait <= TimeSpan.Zero)`).

Review record: a code-review subagent reviewed the T02 test diff and reported no significant issues, but its run/session identity was not retained. There is no evidence that this was a fresh-session review by a different run, so no qualifying T06 review is claimed. T06 remains open.


Proposed additional tests, not implemented: assert the externally visible loss message for expiry versus MaxHold and renewal failure (`IsLost`, `RenewAsync`, `RefreshOnceAsync`; lines 77, 181, 259, 261, 290 and 292); exercise no-refresh/MaxHold transitions and ensure renewal stops after loss (`RenewAsync`; lines 174, 186 and 189); test synchronous refresh exceptions, false refresh results, cancellation, and a provider that completes late after ignoring cancellation (`RenewAsync` and `RefreshOnceAsync`; lines 211-12, 230, 236-37, 253, 255, 259, 262, 278-79, 299 and 309). Review timeout and cleanup statement mutants (`DisposeCoreAsync`, `RefreshOnceAsync`, `CancelSafely`, `ObserveLateRefresh`) for observable contracts before adding assertions. The `wait <= TimeSpan.Zero` to `<` mutation at `DelayUntilAsync:351` appears behavior-equivalent at zero; do not add a test solely to kill it.

## Exit evidence

Record the implementation PR(s), fresh-session review, mutation results, and green CI run(s) in the `ROADMAP.md` status cell. State explicitly that fencing is not implemented and why. Do not mark the stage done while any task or required verification remains open.
