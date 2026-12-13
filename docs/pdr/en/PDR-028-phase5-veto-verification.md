# PDR-028 — Phase 5 remaining veto verification

## Native-first verdict

Use native in-process synchronization and existing provider behavior. Naravel-specific cleanup is justified only for
process-lifetime coordination tables that can grow with dynamic names.

**Status: ACCEPTED — owner-authorized 2026-12-12.**

## Scope

This record covers AV-008, AV-010 and the evidence revalidation of AV-011 and AV-014 through AV-018.

## Decisions

1. **Memcached sub-second TTLs.** Preserve the existing round-up rule: every positive TTL below one second is represented
   as one second. Never map it to a Memcached no-expiry value. Environment-gated real-server tests must prove immediate
   reads and eventual expiry boundaries; mock tests remain useful but do not close the veto.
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
- Memcached: real-server 1 ms, 500 ms, 999 ms and 1-second boundary tests run only with `NARAVEL_TEST_MEMCACHED`.
- Database: JSON-null, expanded InsertGetId bindings, direct raw markers, stale ambient scopes and transaction lease
  cleanup retain their existing named SQLite/matrix regressions.
