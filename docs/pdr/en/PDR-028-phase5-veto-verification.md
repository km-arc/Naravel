# PDR-028 — Phase 5 remaining veto verification

## Native-first verdict

Use native in-process synchronization and existing provider behavior. Naravel-specific cleanup is justified only for
process-lifetime coordination tables that can grow with dynamic names.

**Status: ACCEPTED — owner-authorized 2026-12-12.**

## Scope

This record covers AV-008, AV-010 and the evidence revalidation of AV-011 and AV-014 through AV-018.

## Decisions

1. **Memcached `SetAsync` TTLs.** Memcached counts expiry in whole seconds, and a one-second relative expiry can expire
   before one second of client-observed time. For positive `SetAsync` TTLs, add one safety second: use `ceil(TTL) + 1`
   as relative seconds only when the result is below the 30-day protocol boundary; otherwise encode the rounded-up
   absolute deadline plus the safety second. This may retain values for up to almost two seconds longer than requested.
   The shared cache contract is unchanged. Counters are explicitly out of scope under MCD-003 because Memcached
   counters are unsupported. Environment-gated server tests must prove the boundary behavior; mocks alone do not close
   the veto.
2. **Memory queue state.** Replace the three permanent queue/lock/failed dictionaries with one reference-counted process
   state per connection and queue. Empty states are removed after the last operation. A state with a live queued or
   reserved message remains. The inaccessible private failed-message dictionary is removed because it has no read or
   removal contract.
3. **File queue gates.** A gate remains registered while it has waiting or active operations. The gate is removed after
   the last borrower is released. The cross-process file lock remains in place and is not weakened.
4. **Filesystem aliases.** Do not add case-folding or path rewrite behavior. Queue names keep their existing portable
   folder names, and migration compatibility remains explicit: case-only variants remain aliases on case-insensitive
   filesystems.
5. **Database and transaction evidence.** AV-014 through AV-018 remain verified only through named source and test
   evidence. No production change is made where the existing tests already reproduce the contract.

## Rejected alternatives

- Evicting queue state on wall-clock inactivity: rejected because it can remove state while a concurrent operation is
  using it and does not account for in-flight work.
- Permanently retaining an unused gate "for reuse": rejected because dynamic roots would retain process-lifetime state.
- Silently lower-casing queue names or encoding case-only aliases: rejected because it changes existing on-disk paths.
- Marking an audit item closed solely because code changed: rejected. Every closure requires named reproducible tests.

## Verification

- Memory: 500 dynamic empty-queue probes and 100 concurrent dynamic push/pop/ack operations leave no empty process state.
- File: 500 dynamic queue probes leave no gate entry and 16-worker exact-once tests retain their existing behavior.
- Memcached: fake-clock tests cover the safety second and 30-day relative/absolute encoding boundary. The live
  `SetAsync` boundary cases completed successfully in [follow-up CI run #49101705848](https://github.com/km-arc/Naravel/actions/runs/49101705848); none were skipped.
- Database: JSON-null, expanded InsertGetId bindings, direct raw markers, stale ambient scopes and transaction lease
  cleanup retain their existing named SQLite/matrix regressions.
