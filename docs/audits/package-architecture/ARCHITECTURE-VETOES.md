# Architecture Vetoes — target production architecture

Date: 2026-12-09
Current main source/test baseline for the Database revalidation: `0a88c401c9dbe4ef453ea620fc13633670d288f7` (full CI run [#48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654) passed)
Scope: the twenty reviewed packages Naravel.Foundation, Naravel.Cache, Naravel.Redis, Naravel.Cache.Redis, Naravel.Cache.Memcached, Naravel.Queue, Naravel.Queue.Memory, Naravel.Queue.File, Naravel.Queue.Database, Naravel.Queue.Redis, Naravel.Queue.Coordination, Naravel.Queue.Encryption, Naravel.Events, Naravel.Events.Queue, Naravel.Database, Naravel.Database.Sqlite, Naravel.Database.MySql, Naravel.Database.Postgres, Naravel.Database.SqlServer and Naravel.Database.EntityFrameworkCore.

## Disposition

This is a principal-architect decision, not a suggestion list. Some of the designs below were explicitly approved in earlier PDRs and documented as intentional limitations. That historical approval explains the implementation; it does not make the trade-off safe or acceptable as the target architecture for a reliable, isolated and scalable platform.

**Current disposition:** Database statuses below are revalidated against `main` at `235ea59`; the older release-specific discussions later in this file are historical unless restated in the current-status register. AV-001, AV-004, AV-005, AV-007, AV-009, AV-010, AV-013 through AV-018 are VERIFIED CLOSED. AV-006 is superseded by D-84. AV-002 and AV-019 remain open. AV-003, AV-008 and AV-012 have implementation evidence but retain architecture-level proof gaps. AV-011's traversal and reserved-name cases are fixed; the owner accepted the case-folding limitation in D-96, so the veto is not fully closed.

A veto does not authorize an uncontrolled runtime/API/dependency change. Remediation must be a separate, scoped task with an updated PDR where required. An old PDR approval alone is not a valid reason to move a veto to ACCEPTED RISK.

## Current status register — 2026-12-09

This register is authoritative for current veto status; older "Why this is vetoed" and "Required proof" text preserves the original review and is not a claim that the original defect still exists.

AV-008 was revalidated against main at `b496f34` on 2026-12-12; other register entries retain their prior evidence dates.

| Veto | Current status | Evidence / remaining work |
|---|---|---|
| AV-001 | VERIFIED CLOSED | Flush behavior fixes are recorded under CCH-001, CRD-002 and MCD-006 in [FINDINGS.md](FINDINGS.md). Optional Memcached epoch/admin flush questions are outside this veto. |
| AV-002 | OPEN — residual fencing risk | R36.3 implements lease fencing, but Redis failover can regress counters and the protected resource must enforce tokens; see CCH-004 and MCD-007 in [FINDINGS.md](FINDINGS.md). |
| AV-003 | IMPLEMENTED; PROOF OPEN | CCH-008 has bounded tag metadata; broader lifecycle/stress proof remains outstanding. |
| AV-004 | VERIFIED CLOSED | Async Redis acquisition and removal of Memcached counters as unsupported operations; RED-002 and MCD-009 in [FINDINGS.md](FINDINGS.md). |
| AV-005 | VERIFIED CLOSED | Per-topology client registry and isolation/sharing tests; MCD-008 in [FINDINGS.md](FINDINGS.md). |
| AV-006 | SUPERSEDED | Owner decision D-84; FND-004 in [FINDINGS.md](FINDINGS.md). |
| AV-007 | VERIFIED CLOSED | Bounded cache/lock telemetry and cardinality regression coverage; CCH-007 in [FINDINGS.md](FINDINGS.md). |
| AV-008 | OPEN — repeated live confirmation pending | The original test's missing 1-ms item is not by itself a defect reproduction: it asserted immediate presence after a 1-ms TTL, while the test invocation took 33 ms. Independently, Aerx 3.4.4 truncates absolute deadlines to Unix seconds and can expire longer positive TTLs early. Naravel now ceilings the requested deadline; deterministic boundary cases and a real-server test that repeats five near-boundary batches, records client timestamps, checks Memcached meta-protocol TTL, and verifies expiry are added. Keep this veto OPEN until the updated live test is stable across repeated CI runs; local Memcached was unavailable. See MCD-010 in [FINDINGS.md](FINDINGS.md). |
| AV-009 | VERIFIED CLOSED | R36.4 durable dispatch state and reconciliation; QUE-001 and RQR-004 in [FINDINGS.md](FINDINGS.md). |
| AV-010 | VERIFIED CLOSED | PDR-028 replaces Memory permanent dictionaries with reference-counted reclaimable state and reference-counted File gates; dynamic-probe/concurrency regressions passed locally; MEM-001 and FILE-002 in [FINDINGS.md](FINDINGS.md). |
| AV-011 | PARTIALLY RESOLVED | Traversal and reserved names are rejected; case-only aliases remain accepted risk D-96; FILE-001 and FILE-007 in [FINDINGS.md](FINDINGS.md). |
| AV-012 | IMPLEMENTED; MULTI-WORKER PROOF OPEN | Invalid timeouts are rejected; two-worker/reclaim evidence and independent verification remain outstanding; DBQ-001, FILE-004 and RQR-001 in [FINDINGS.md](FINDINGS.md). |
| AV-013 | VERIFIED CLOSED | R36.3 binds ownership to the lock lease; R37 adds deterministic stale-owner and barrier-held-release interleaving tests; QCO-001 in [FINDINGS.md](FINDINGS.md). |
| AV-014 | VERIFIED CLOSED | `JsonText(null)` plus four-dialect compile assertions and SQLite execution regression; DBC-001 in [FINDINGS.md](FINDINGS.md), main CI run [#48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654). |
| AV-015 | VERIFIED CLOSED | Final expanded binding-count guard and all-dialect boundary regression; DBC-002 in [FINDINGS.md](FINDINGS.md), main CI run [#48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654). |
| AV-016 | VERIFIED CLOSED | Direct raw SQL rejects reserved `@pN` markers; DBC-003 in [FINDINGS.md](FINDINGS.md), main CI run [#48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654). |
| AV-017 | VERIFIED CLOSED | PR #328 and database matrix CI; DBC-004 in [FINDINGS.md](FINDINGS.md). |
| AV-018 | VERIFIED CLOSED | Fault-injection disposal tests prove the owned connection lease is attempted once and both errors are retained; DBC-005 in [FINDINGS.md](FINDINGS.md), main CI run [#48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654). |
| AV-019 | OPEN | SQL-001 in [FINDINGS.md](FINDINGS.md). |
| AV-020 | IMPLEMENTED; STRESS PROOF OPEN | Deterministic lease lifecycle/fake-clock tests cover renewal, loss and disposal; independent 20-run contention proof remains. |
| AV-021 | IMPLEMENTED; MULTI-WORKER PROOF OPEN | Reservation-aware terminal operations and fake-clock reclaim are implemented for Memory/File/Database/Redis; broker and live two-worker proof remains provider-gated. |
| AV-022 | IMPLEMENTED | Memory locks/leases and reclaim-sensitive queue paths use injected `TimeProvider`; SQLite lease expiry uses UTC ticks. |
| AV-023 | VERIFIED CLOSED | Memcached locks, fencing, unique-job locks and queue reservation use throw explicitly; no safe fallback or cache-only queue path remains. |
| AV-024 | NOT APPLICABLE | RabbitMQ and Kafka own redelivery/acknowledgement; Naravel does not reclaim broker delivery state. |

## Veto register

### AV-001 — P1: Store/scope flush must never escape its namespace

**Affected findings:** CCH-001, CRD-002, MCD-006. CCH-009 was found while fixing the first two; it is a key-identity gap and not a flush problem, and the owner accepted it (D-95).

**Status: FIXED on 2026-11-17 and 2026-11-18; the veto is not superseded.** Owner decision AD-003 is recorded as option A, in the design that the owner approved in the conversation (deletion by prefix, not an epoch counter). The owner merged PR #298 (merge `e196546`), PR #299 (merge `0ae187f`) and PR #305 (merge `f1efc6f`). For PR #298, CI [run 44047290839](https://github.com/km-arc/Naravel/actions/runs/44047290839) on the PR branch (head `82f8100`) is green on Windows, macOS and Ubuntu and in the provider job, and CI [run 44048059368](https://github.com/km-arc/Naravel/actions/runs/44048059368) on `main` at the merge is green too. For PR #299, CI [run 44049283760](https://github.com/km-arc/Naravel/actions/runs/44049283760) on the PR branch (head `3be0bba`) is green on Windows, macOS and Ubuntu and in the provider job, and CI [run 44053102520](https://github.com/km-arc/Naravel/actions/runs/44053102520) on `main` at the merge is green too. Fixed: (1) `RedisCacheStore.FlushAsync` no longer removes the keys of distributed locks, looks at every endpoint before it deletes anything and throws `InvalidOperationException` when a primary is not connected, and deletes in bounded batches of single-key deletes (CRD-002, PR #298); (2) `ScopedCacheStore.FlushAsync` removes only the keys under its own prefix, and the scopes nested under it, through the new optional interface `IPrefixFlushableCacheStore`, which `MemoryCacheStore`, `RedisCacheStore`, `CacheFake` and `ScopedCacheStore` implement; a store without it, which includes Memcached, makes the scope throw `NotSupportedException` instead of clearing more (CCH-001, PR #299); (3) `MemcachedCacheStore.FlushAsync` no longer calls `FlushAllAsync`: it throws `NotSupportedException` and removes nothing, so no flush of any Memcached store clears a shared cluster (MCD-006, PR #305; CI [run 44296601517](https://github.com/km-arc/Naravel/actions/runs/44296601517) on the PR branch (head `08dee6a`) is green on Windows, macOS and Ubuntu and in the provider job, and CI [run 44298367304](https://github.com/km-arc/Naravel/actions/runs/44298367304) on `main` at the merge (`f1efc6f`) is green too). `RedisProviderTests`, `RedisFlushServerTests` and `ScopedFlushTests` cover the first two against a stand-in Redis server, a real Redis server and a real Memcached server, and `MemcachedProviderTests` and `ScopedFlushMemcachedServerTests` cover the third with a counting stand-in client and a real Memcached server in the provider job, so the required proof is present for Redis, for scopes and for the raw Memcached store; for Memcached it takes the form that a flush is refused and no key of the cluster is removed. Not done, and not required by this veto: the Memcached epoch question is not decided, and a separately named administrative cluster flush is not provided (it needs an owner decision). Two keys that join to the same text through the colon still share an entry (CCH-009); that is a key-identity question, not a flush, and the owner accepted it (D-95, 2026-11-18). The independent review and the mutation testing that `AGENTS.md` asks for on a concurrency-sensitive change were NOT RUN. The text below is the original veto, kept as history.

**Why this is vetoed:** ScopedCacheStore.FlushAsync delegates to the backing store and therefore escapes a user/tenant scope. The Memcached adapter maps an ordinary store flush to Enyim FlushAllAsync, which clears every key on every working node in the shared client pool. Redis FlushAsync also must not report success after skipping required disconnected primaries. These behaviours either delete unrelated data or leave stale data while claiming invalidation succeeded. This violates the namespace semantics and isolation expected of a cache store.

**Required target design:** all ordinary store/scope flushes must affect exactly the requested namespace and must be complete-or-fail. A cluster-wide destructive flush may exist only as a separately named administrative operation with explicit cluster-level intent. If a provider cannot safely implement scoped invalidation, the operation must fail explicitly rather than widening its blast radius. Any Memcached epoch/generation mechanism must use control state that cannot be evicted/reset while old entries remain reachable; a plain evictable Memcached key is not sufficient.

**Required proof:** multi-store and multi-scope tests with unrelated base/store/tenant keys; Redis disconnected/partial-primary tests; Memcached real-server tests showing flush of one store/scope leaves all other keys intact; generation eviction/restart tests proving stale values never reappear.

### AV-002 — P1: Distributed lock and rate-limiter mutual exclusion must be real

**Affected findings:** CCH-004 (verified closed) and MCD-007 (VERIFIED CLOSED by provider removal under AD-023 in PR #343, merge `6f56591`; main CI run #45874555721 was green). AV-002 remains open for Redis failover and protected-resource fencing limitations; the 0.3.0 release disposition below is historical.

**Why this is vetoed:** Memcached release performs GET-token, local compare, then unconditional DELETE. A lease can expire after the read and a new owner can acquire before the old owner's DELETE, allowing the stale owner to delete the new owner's lock. Separately, CacheRateLimiter uses a fixed 30-second lock TTL without renewal/fencing or a proven upper bound for its multi-await critical section. Both undermine the mutual-exclusion guarantee callers reasonably infer from ICacheLock.

**Required target design:** atomic token-conditioned release is necessary but is not, by itself, proof that a stale holder cannot continue its critical section after lease expiry. Any correctness-grade distributed critical section must either use a fencing token that the protected resource validates on every relevant mutation, or another enforceable mechanism that rejects work from an expired owner. For `CacheRateLimiter`, prefer one atomic backend-side state transition for check/increment/window handling over a multi-await critical section protected only by a fixed lease. Where a backend cannot provide the required guarantee, do not expose it as a correctness-grade distributed lock and do not use it for cross-instance rate limiting/coordination. A lock timeout or lease expiry must never silently permit overlapping writes.

**Required proof:** a deterministic stale-owner interleaving test (A acquires; A's lease expires; B acquires; A resumes; the protected resource rejects A's stale mutation; B remains valid); two-limiter-instance test that stalls the first operation beyond its lease and proves the limit is never exceeded; expiry, cancellation and backend-timeout tests.

**Owner decision and implementation history:** AD-002 steps 1 through 4b and AD-023 were implemented by PRs #324, #330, #334, #338, #341 and #343. The 0.3.0 release disposition on 2026-12-01 was limited to that release and is historical. The 0.4.0 direct `ICacheLock` redesign was implemented by R36.3 PR #363; current main CI [run #48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. This does not close AV-002: Redis failover can regress fencing counters, resource-side token enforcement is required, and fencing does not remove all risks from cooperative lease-loss cancellation. See AD-002 and CCH-004 in the current status register.

### AV-003 — P2: Tag-version metadata needs a safe bounded lifecycle

**Affected finding:** CCH-008.

**Current status:** R36.2 PR #361 implements a finite tagged-value TTL cap, expiring random version tokens and options-reload behavior. Focused cap/reload tests and current main CI passed; the broader lifecycle/stress proof required by this veto remains open (CCH-008).
**2026-12-09 evidence:** `TaggedCacheStoreTests.Tagged_writes_use_the_cap_and_reject_a_larger_ttl`, `Tag_versions_are_random_and_read_current_live_options`, `Tag_reads_and_writes_use_a_stable_initial_version_until_flushed`, and `Flushing_a_tag_invalidates_entries_with_that_tag_only` verify bounded write TTL, random generation and invalidation. They do not constitute the veto's required high-cardinality lifecycle/stress proof, so status remains proof-open.

**Why this is vetoed:** every distinct tag ever flushed leaves a no-TTL version key. High-cardinality tags make backing-store metadata grow monotonically in long-running installations. A blind TTL is unsafe: after a version key expires or is evicted, treating its version as zero can make an old unexpired tagged value reachable again.

**Required target design:** choose an enforceable bounded/reusable tag contract or a generation/epoch and reclamation design that cannot reset while old values remain reachable. If the design requires finite TTL for tagged entries, enforce and document it rather than assuming callers comply.

**Required proof:** high-cardinality stress across the full lifecycle; reclamation tests with tagged entries that have no TTL; verify that cleanup/eviction/restart can never resurrect an invalidated value.

### AV-004 — P2: Network I/O must be genuinely asynchronous

**Affected findings:** RED-002, MCD-009.

**Current status:** R36.1 PR #359 uses async Redis acquisition. Memcached counter operations are unsupported and fail explicitly, so they no longer perform synchronous network I/O; current main CI passed. RED-002 and MCD-009 are closed, while AD-005 in [OWNER-DECISIONS.md](OWNER-DECISIONS.md) records the Memcached counter scope decision.

**Why this is vetoed:** first Redis use invokes synchronous ConnectionMultiplexer.Connect; Memcached counters wrap synchronous socket operations in Task.Run. The latter occupies shared ThreadPool workers while waiting on network I/O; moving blocking I/O to a worker is not an asynchronous implementation. Under cold-start concurrency or slow backend conditions this can increase worker pressure and tail latency.

**Required target design:** create/pre-warm Redis connections through an async initialization path before synchronous Cache/Queue consumers use them; synchronous access may return only an already initialized connection. Provide genuinely asynchronous Memcached counter operations through a supported client/API or maintained adapter. Do not hide synchronous I/O behind Task.Run.

**Required proof:** controlled asynchronous connection-open tests with cancellation and concurrent first use; slow-Memcached load tests measuring worker usage/queueing while unrelated application work remains schedulable; counter atomicity and TTL-contract tests.

### AV-005 — P2: Named Memcached stores need independently scalable server pools

**Affected finding:** MCD-008.

**Current status:** R36.2 PR #361 registers one client per normalized topology. Same-topology sharing and different-pool isolation tests passed in current main CI; MCD-008 is verified closed.

**Why this is vetoed:** current registration rejects any named Memcached stores whose normalized server lists differ and registers one global Enyim client. Named stores therefore cannot isolate workloads, capacity, regions or failure domains across clusters.

**Required target design:** create/reuse one client per canonical normalized server-pool configuration. Identical pools share a client; distinct pools are independent. Reload and disposal must retire each pool only when its dependants are safe and dispose the underlying client exactly once.

**Required proof:** two different clusters register and operate independently; same-topology stores share a client; changing one topology does not retire another; disposal exactly once; one cluster outage does not take down the other store.

### AV-006 — P2: Late resource cleanup failures must be observable

**Affected finding:** FND-004.

**Status: SUPERSEDED on 2026-11-10 by an explicit owner decision.** The owner decided (`roadmap/AUDIT.md` D-84, R32.T02, PR #259) that a failure while disposing a driver that finishes creation after its manager was disposed stays unreported, and `docs/en/foundation.md` documents how to prevent it ("Disposing while a driver is still being created"). `src/Naravel.Foundation/Manager.cs` is unchanged by that decision. The text below is the original veto, kept as history; it is no longer a required remediation.

**Why this is vetoed:** Foundation silently catches every exception while disposing a driver that finishes creation after its manager has already been disposed. Avoiding an unobserved background exception is correct; making a resource-release failure invisible is not.

**Required target design:** route the late-disposal failure to a manager-owned diagnostic/logging mechanism while preserving the guarantee that other resources are cleaned up and no background exception is left unobserved.

**Required proof:** a gated driver factory completes after manager disposal and returns a driver whose disposal throws; assert exactly-once disposal and a structured, observable failure without an unobserved task exception.

### AV-007 — P2: Cache and Lock need provider-neutral operational telemetry

**Affected finding:** CCH-007.

**Current status:** R36.2 PR #361 adds bounded Cache/Lock telemetry and maps unregistered limiter names to a constant tag. The 1,000-name cardinality regression test and current main CI passed; CCH-007 is verified closed.

**Why this is vetoed:** the Naravel.Cache meter currently instruments the rate limiter but not the store and lock contracts. Operators cannot compare Memory, Redis, Memcached and custom providers through one consistent surface or detect latency, miss-rate and failure changes at the abstraction boundary.

**Required target design:** bounded metrics and activities for cache hit/miss, write/remove, operation latency/failure, and lock acquisition/contended/failure. Never emit keys, values, subject identifiers, tokens, credentials or connection strings; avoid unbounded tag dimensions.

**Additional second-pass evidence:** `CacheRateLimiter.AttemptAsync` accepts any non-empty caller-supplied `limiter` string and records it as a metric tag (and activity tag). The API does not constrain this to a finite registered policy set. Applications that derive limiter names from request/user/tenant data can therefore create unbounded metric cardinality. This is part of AV-007, not a separate closure or a claim that every application currently does this.

**Required proof:** MeterListener and ActivityListener tests for every operation outcome, asserting stable low-cardinality tags and the absence of sensitive/high-cardinality values. Include repeated attempts with many distinct limiter strings and prove metric dimensions remain bounded.

### AV-008 — P2: Positive TTL must never become permanent storage

**Affected finding:** MCD-010.

**Current status: OPEN — repeated live confirmation of the final `SetAsync` policy is pending.** The Memcached
provider now installs a custom Aerx expiration calculator. For positive `SetAsync` TTLs, it adds a one-second safety
margin, encodes relative seconds below the 30-day protocol boundary, and otherwise encodes a rounded-up absolute Unix
deadline. Memcached remains whole-second precision, and this policy may retain a value for up to almost two seconds
longer than requested. It does not change the shared cache contract or apply to counters; counters remain unsupported
under MCD-003.

**Live failure evidence:** the original 1-ms immediate-read test failed in CI run
[#48981013402](https://github.com/km-arc/Naravel/actions/runs/48981013402), but the test invocation took 33 ms, so
that result alone did not prove early expiry. A later instrumented real-server run
[#49096510979](https://github.com/km-arc/Naravel/actions/runs/49096510979) observed Memcached's server time advance
to the next Unix second while the client clock was still before the requested deadline, confirming early expiration
from whole-second absolute-deadline truncation. A separate raw-protocol probe with a literal one-second relative
expiry failed after 904 ms in run [#49097742644](https://github.com/km-arc/Naravel/actions/runs/49097742644);
therefore simply rounding the relative TTL upward is insufficient. The probe was diagnostic, not a test of the final
`SetAsync` policy. Earlier successful runs
[#48982118434](https://github.com/km-arc/Naravel/actions/runs/48982118434) and
[#48982684872](https://github.com/km-arc/Naravel/actions/runs/48982684872) did not establish stability.

**Remediation evidence:** deterministic tests `Positive_ttl_ceil_adds_a_safety_second_to_relative_expiry`,
`Relative_expiration_switches_to_absolute_before_the_30_day_protocol_limit`,
`Expirations_outside_the_memcached_protocol_range_fail_explicitly`, and
`Null_and_unbounded_expirations_remain_unexpired` cover rounding, protocol bounds and preserved no-expiry values.
`Registered_memcached_expiration_calculator_uses_the_host_time_provider` and
`Alternate_topology_expiration_calculator_uses_the_registry_time_provider` cover both client-registration paths.
`Real_server_subsecond_expiry_boundaries_round_up_and_expire` checks Memcached server TTL and eventual expiry.
`Real_server_relative_one_second_expiry_survives_nine_tenths_of_a_second` exercises production `SetAsync` rather than
a raw protocol write, repeats five attempts near second boundaries, and verifies survival after about 900 ms. These
live tests were skipped locally because `NARAVEL_TEST_MEMCACHED` is unset. AV-008 stays OPEN until the final
implementation passes repeated live Memcached runs; no passing run of this final policy is recorded yet.

**Why this is vetoed:** Aerx.Memcached.Client 3.4.4's default calculator truncates absolute deadlines, and Memcached
also evaluates relative expirations against whole-second server time. Both paths have produced real-server early
expiry. The new custom calculator is intended to protect `SetAsync` with a safety second; its repeated live evidence
is still required before closure. Memcached counters are unsupported under MCD-003 and are outside this veto.

**Required target design:** retain the approved provider-specific safety margin and verify it repeatedly against a
real Memcached server at both relative/absolute encoding boundaries. Do not change Memory/Redis TTL precision or add
a shared-contract minimum TTL.

**Required proof:** real Memcached `Set` expiry tests at 1 ms, 500 ms, 999 ms and 1 second, including writes around
the server's second boundary, that prove the value remains available for at least its requested lifetime and
eventually expires. Retain the 30-day relative/absolute boundary check. Do not add counter tests: Memcached counter
operations are unsupported.

### AV-009 — P2: Batch dispatch must recover from partial publication

**Affected findings:** QUE-001, RQR-004.

**Current status:** R36.4 persists batch/member dispatch state, exposes partial-dispatch recovery and reconciles stale members. PR #368 and current main CI passed; QUE-001 and RQR-004 are verified closed. Atomic publication across arbitrary brokers is not claimed.

**Why this is vetoed:** `IJobDispatcher.BatchAsync` registers the entire planned job count before publishing messages one by one. A failure after one or more successful publishes leaves a batch whose un-published members can never reach a terminal state; the API throws before returning the batch identity. Persistent batch state can remain pending indefinitely, without an observable recovery handle.

**Required target design (implemented):** a partial batch dispatch must be explicit, discoverable and recoverable. Every planned member has durable dispatch state, and a failure does not strand an unreachable batch. Heterogeneous queue connections and brokers do not share an assumed transaction. The owner-approved contract is recorded in AD-009; see the current-status register above for the verification state.

**Required proof:** inject failure on the Nth publish, during message construction and during cancellation; prove the batch identity and every member's final/recoverable state remain observable after repository recreation, without silently losing already-published jobs.

### AV-010 — P2: In-process queue state must have a bounded lifetime

**Affected findings:** MEM-001, FILE-002.
**2026-12-12 evidence:** PDR-028 authorizes reference-counted reclaimable state. `Dynamic_empty_queue_probes_do_not_leave_process_lifetime_state`
and `Concurrent_dynamic_queue_use_and_terminal_cleanup_leave_no_empty_state` passed for Memory; `Dynamic_file_queue_probes_do_not_leave_gate_state`
passed for File. The implementation removes empty Memory states and unreachable failed payload state, and removes File gates
only after the last waiting/active borrower has released. Live Redis/Database providers are not relevant to this veto.

**Why this is vetoed:** `MemoryQueueDriver` keeps queue lists, per-queue lock objects and failed message envelopes in static dictionaries for the lifetime of the process. Empty/misspelled queue probes allocate permanent list/lock entries; every terminal failure retains its full message payload in a private dictionary that has no read or removal path. `FileQueueDriver` also keeps a static `QueueGates` dictionary of `SemaphoreSlim` instances keyed by full root path and queue name, with no reclamation/disposal path. These process-local coordination tables grow for every distinct queue/root pair and persist for the process lifetime.

**Required target design:** preserve the documented sharing of same-name Memory connections within one process and File-driver coordination for the same physical queue path, but ensure empty queue/lock/gate entries and failed-message state have a safe, bounded lifecycle. Do not remove/dispose a gate while a concurrent operation may still be using it. Remove the inaccessible duplicate Memory failed store or define an explicit, bounded inspection/removal contract.

**Required proof:** high-cardinality queue/root probe and terminal-failure tests demonstrate state reclamation; concurrent pop/ack/cleanup tests prove no duplicate reservation or lost message; two Memory driver instances with the same connection name and File driver instances sharing the same root/queue still coordinate correctly.

### AV-011 — P1: File queue names must not escape or alias the configured root

**Affected findings:** FILE-001, and FILE-007, its residual case.

**2026-12-12 evidence:** `FileDriverQueueNameTests` revalidates traversal, rooted paths, separators, control characters,
Windows device names and accepted queue-name folder identity. Its portable-name test also documents and preserves the
owner-accepted case-only alias limitation on Windows and macOS-default case-insensitive filesystems; no path rewrite or
storage migration was introduced.

**Status: FIXED on 2026-11-15 and 2026-11-19; the veto is not superseded.** Owner decision AD-014 is recorded as option A: the owner merged PR #293 (merge `6052441`), whose description said it implemented option A and asked for that confirmation. `FileQueueDriver` now uses a queue name unchanged when it holds only ASCII letters, digits, `_` and `-`, and `.` only between two other characters, and rejects every other name with an `ArgumentException` before a folder is made or a gate is taken; `Sanitize` is gone. `tests/Naravel.Queue.Tests/FileDriverQueueNameTests.cs` runs every operation that takes a queue name against dot segments, rooted and drive-qualified names, separators, empty and invalid-only names, control characters, `null`, accepted names, and the `a/b` against `ab` collision. CI [run 43751562401](https://github.com/km-arc/Naravel/actions/runs/43751562401) on the PR branch is green on Windows, macOS and Ubuntu, and CI [run 43752294489](https://github.com/km-arc/Naravel/actions/runs/43752294489) on `main` at the merge is green too. That fix left out two cases, recorded as FILE-007. The Windows reserved device names `con`, `prn`, `aux`, `nul`, `com0` to `com9` and `lpt0` to `lpt9` were rejected on 2026-11-19 by PR #308 (merge `76e5433`), on every host, in any letter case, with or without an extension, by the same `ArgumentException`; `FileDriverQueueNameTests` covers the rejected names on every operation and the look-alike names that keep working, and CI [run 44376790342](https://github.com/km-arc/Naravel/actions/runs/44376790342) on the PR branch (head `d511c89`) is green on Windows, macOS and Ubuntu, and CI [run 44503258037](https://github.com/km-arc/Naravel/actions/runs/44503258037) on `main` at the merge (`76e5433`) is green too. The other case, a file system that ignores letter case giving `Emails` and `emails` one folder, was accepted by the owner and not changed (D-96, 2026-11-18): forcing lowercase names would change the folder of an existing queue such as `Reports` on Linux and strand its jobs, and rejecting capital letters would break existing names; the queue guide and the NuGet page say so. The independent review and the mutation testing that `AGENTS.md` asks for on a security-sensitive change were NOT RUN for either change, and what Windows does with a reserved device name in this driver was never reproduced; the rejection rests on Microsoft's file-naming rules. The text below is the original veto, kept as history.

**Why this is vetoed:** `FileQueueDriver.Sanitize` deletes invalid filename characters rather than validating or injectively encoding queue names. The dot-segment name `..` survives unchanged, so combining it with the configured base path and the `pending`, `reserved` or `failed` suffix can write outside that root. Different logical names can also collapse to the same sanitized directory (for example, a slash-containing name and the name without the slash). This breaks filesystem containment and queue namespace isolation.

**Required target design:** every accepted queue name must map injectively to one directory component under a canonicalized base root. Reject unsafe names or use an injective encoding; prove the final path remains below the configured root. Do not delete characters and assume that the result is safe. The compatibility/migration policy for existing on-disk queue directories is owner decision AD-014.

**Required proof:** path traversal, rooted-path, dot-segment and colliding-name tests on Windows and Linux; prove all accepted directories remain inside the base root and distinct accepted queue names cannot read or settle each other's messages.

### AV-012 — P2: Reclaiming drivers must reject non-positive visibility timeouts

**Affected findings:** DBQ-001, FILE-004, RQR-001 (and any other reclaim-capable driver that accepts a non-positive timeout).

**Status: FIXED on 2026-11-20; the veto is not superseded.** The File driver was fixed by PR #311 (merge `191f32e`) and the Database and Redis drivers by PR #313 (merge `b491ccc`): each driver's constructor throws `ArgumentOutOfRangeException` for a timeout of zero or less, and its registration throws `InvalidOperationException`, naming the store and the setting, when the store is first resolved; the Redis registration checks before it opens a connection (FILE-004, DBQ-001, RQR-001). Owner decision AD-017 was confirmed by the owner on 2026-11-20 as the option "a strictly positive timeout only". `FileDriverVisibilityTimeoutTests`, `DatabaseVisibilityTimeoutTests` and `RedisVisibilityTimeoutTests` cover the refusals. For PR #311, CI [run 44728779249](https://github.com/km-arc/Naravel/actions/runs/44728779249) on the PR branch and [run 44729742023](https://github.com/km-arc/Naravel/actions/runs/44729742023) on `main` are green; for PR #313, CI [run 44731949132](https://github.com/km-arc/Naravel/actions/runs/44731949132) on the PR branch (head `1c1c461`) is green on Windows, macOS and Ubuntu, and CI [run 44733452713](https://github.com/km-arc/Naravel/actions/runs/44733452713) on `main` at the merge (`b491ccc`) is green too. No other queue driver in `src/` takes a visibility timeout (checked by searching the source). The "Required proof" below is only partly met: no two-worker test exists for any of the three drivers; the nearest is `A_message_reserved_by_a_crashed_worker_is_reclaimed_after_the_visibility_timeout` for the File driver, which pops a second time on the same driver within a short timeout. The independent review and the mutation testing that `AGENTS.md` asks for on reservation timing were NOT RUN. The text below is the original veto, kept as history.
**2026-12-09 evidence:** `DatabaseVisibilityTimeoutTests`, `RedisVisibilityTimeoutTests`, `MemoryQueueTimeProviderTests.Memory_registration_rejects_a_non_positive_visibility_timeout` and the File timeout tests cover constructor/configuration rejection. The existing reclaim tests cover stale delivery, but the remaining required independent two-worker/live evidence is not changed by this evidence.

**Why this is vetoed:** Database, File and Redis drivers expose a visibility timeout that controls when an in-flight reservation can be reclaimed, but their public constructors currently accept zero/negative values without rejecting them. In Database, `staleBefore = now - visibilityTimeout`; in File, elapsed time is compared directly with the timeout; Redis similarly computes the reservation deadline from the configured value. A zero/negative setting therefore makes a live reservation immediately eligible for reclaim, allowing two workers to execute the same message concurrently.

**Required target design:** every driver that reclaims reservations must require a strictly positive visibility timeout at constructor and configuration boundaries. Invalid values must fail fast with a message naming the store and option. Drivers that do not use visibility reclaim should expose `null`, not a non-positive duration.

**Required proof:** constructor and DI tests reject zero/negative values for every reclaim-capable driver; two-worker tests prove that a live reservation cannot be reclaimed before a positive timeout; preserve the existing positive default and stale-reservation behavior.

## Historical PDR decisions explicitly vetoed

- PDR-007: cluster-wide Memcached flush (AV-001), non-atomic Memcached lock release (resolved by removal under AD-023) and fixed rate-limit lock lease (resolved by PR #324) (AV-002), single shared Memcached pool (AV-005), blocking counter workaround (AV-004), unbounded tag version keys (AV-003), and limiter-only Cache telemetry/high-cardinality limiter tags (AV-007).
- PDR-012: partial batch publication can leave permanently-pending batches (AV-009); unbounded process-local Memory queue state and File gate table (AV-010); unsafe File queue path mapping (AV-011); non-positive reclaim visibility timeouts (AV-012).
- PDR-010 / D-66: synchronous first Redis connection (AV-004).

The PDRs retain their original approval text as historical context and append the veto disposition. They must not be read as approval to ship these constraints as the final production architecture.

## Verification status

- This reconciliation changes documentation only; it does not modify runtime code or tests.
- Baseline validation: current main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed.
- Current closures and remaining proof are listed in the current status register above and [FINDINGS.md](FINDINGS.md). Older follow-up notes in the original review are retained as history.
- Next gate: complete the proof gaps and unresolved work in the current-status register. R36 and owner decisions AD-001 through AD-023 are complete; completion of those stages does not itself close every veto.


## Owner decisions and contract observations

The following item is a resolved owner decision, not an open veto. Other decisions and their implementation status are in [OWNER-DECISIONS.md](OWNER-DECISIONS.md).

- **AD-001 / MCD-011 — explicit zero TTL:** the owner chose option A on 2026-11-21: zero or negative TTL means already expired and removes the key, while `null` means no expiry. PR #319 implemented the decision; MCD-011 is verified closed in [FINDINGS.md](FINDINGS.md).
- Other owner decisions that affect remaining proof are recorded in [OWNER-DECISIONS.md](OWNER-DECISIONS.md); historical PDR wording is not treated as a current decision.


### AV-013 — P2: Unique-job owner metadata must be fenced with the lock lease

**Affected finding:** QCO-001.

**Historical release disposition (2026-12-01):** remediation was deferred for 0.3.0; this is superseded by the 0.4.0 implementation below.

**Current status: VERIFIED CLOSED.** R36.3 PR #363 removes the separate owner key and binds ownership to the lock lease. R37 adds `UniqueJobTests.Stale_unique_owner_release_or_modify_cannot_change_a_new_owner` and `UniqueJobTests.Barrier_held_stale_release_finishes_after_a_new_owner_acquires`; both run against a fake clock/barrier and prove stale release/modification cannot change the new owner. Main CI [run #48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) and the R37 local suites pass. A Redis live variant remains env-gated.

**Why this is vetoed:** `CacheUniqueJobGate` stores message ownership separately from the Cache lock. The release path validates an owner record, releases the token-owned lock, then unconditionally removes the owner key. A newer dispatch can acquire the released lock and write its owner record before that remove runs; the stale releaser then deletes the newer record. A delayed owner write can also overwrite a newer lease's metadata after the earlier lock expires. Token-fencing the lock does not fence the separate metadata mutation.

**Required target design (implemented):** atomically bind the message owner to the lock lease so a stale owner cannot overwrite or remove metadata belonging to a newer lease. Preserve the optional Queue/Cache package boundary and fail explicitly where the backend cannot support the guarantee. The implementation is specified by owner decision AD-021; its deterministic regression proof remains outstanding.



### AV-014 — P2: JSON-path updates must represent JSON null correctly

**Status: FIXED — VERIFIED CLOSED.** `Grammar.JsonText(null)` now returns the JSON literal `null`. `QueryUpdateTests` verifies JSON-null encoding for SQLite, MySQL and PostgreSQL, retains SQL Server's explicit `NotSupportedException`, and `QueryUpdateExecutionTests.Json_path_null_writes_json_null_without_clearing_the_column` verifies the real SQLite result. Main CI run [#48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654) passed.
**2026-12-12 revalidation:** `QueryUpdateTests.Json_path_null_writes_json_null_without_clearing_the_column` and the
SQLite execution path passed in the local focused suite.

**Affected finding:** DBC-001.

**Why this is vetoed:** SQLite, MySQL and PostgreSQL JSON-path update compilers call `JsonText(value!)`; the JSON serializer helper has no null case and dereferences the null value. The documented JSON-path null update therefore fails before SQL is generated on three supported dialects, while SQL Server explicitly rejects this operation because its `json_modify` semantics delete the key.

**Required target design:** encode JSON null as the JSON literal `null` for SQLite/MySQL/PostgreSQL, retain SQL Server's explicit unsupported behavior unless a separate delete-key API is approved, and test the actual database semantics.

### AV-015 — P2: Every insert compiler path must enforce the final expanded parameter count

**Status: FIXED — VERIFIED CLOSED.** `Grammar.CompileInsertGetId` checks `context.Bindings.Count` after `AppendInsertValues` expands `Raw` bindings. `ParameterLimitTests.InsertGetId_enforces_the_parameter_limit_on_expanded_Raw_values` verifies at-limit and limit+1 cases, including a Raw expression combined with another column, on all four dialects. Main CI run [#48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654) passed.
**2026-12-12 revalidation:** `ParameterLimitTests.InsertGetId_enforces_the_parameter_limit_on_expanded_Raw_values`
passed locally for the final expanded binding count.

**Affected finding:** DBC-002.

**Why this is vetoed:** `Raw` values can expand to multiple bound parameters. Batch insert checks the final binding count after expansion, but `CompileInsertGetId` checks only the number of columns and returns without checking the expanded count.

**Required target design:** enforce the dialect limit after all raw expressions have expanded, for every statement-producing compiler path. A statement over the limit must fail before provider execution.

### AV-016 — P2: Direct raw SQL must reserve the generated `@pN` marker namespace

**Status: FIXED — VERIFIED CLOSED.** `DatabaseExecutor.Prepare` now rejects the reserved `@pN` namespace before replacing positional `?` placeholders. `QueryExecutionTests.Direct_raw_sql_rejects_reserved_parameter_markers_and_allows_other_names` covers direct `IDatabase` query and statement entry points while preserving ordinary names such as `@userId`. Main CI run [#48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654) passed.
**2026-12-12 revalidation:** `QueryExecutionTests.Direct_raw_sql_rejects_reserved_parameter_markers_and_allows_other_names`
passed locally across direct raw query and statement entry points.

**Affected finding:** DBC-003.

**Why this is vetoed:** Query raw methods and `Raw` reject `@pN` markers, but direct `IDatabase` raw SQL passes through `DatabaseExecutor.Prepare` without the same check. A caller's existing marker can alias a generated marker and silently change the SQL's meaning.

**Required target design:** apply one consistent reserved-marker rule at the lowest shared preparation boundary, without silently rewriting user SQL.

### AV-017 — P2: Ambient transaction scopes must be invalidated at owner completion

**Affected finding:** DBC-004.

**Status: FIXED — VERIFIED CLOSED.** AD-022 option A was implemented by PR #328 (merge `010b0d7eef8f71d87056c1dd11c5138c7299b841`). Main CI run `46415126843` on commit `3107dfb751ede678dabefaf89153c02da1c98dd8` passed the regression tests and all three database matrix jobs. The merge commit is an ancestor of that main run.
**2026-12-12 revalidation:** `TransactionTests.Work_started_in_the_callback_and_not_awaited_is_refused_after_the_commit`
and `TransactionTests.The_database_of_a_manual_transaction_is_refused_after_the_commit_and_after_the_rollback` passed
locally.

**Original risk:** `AsyncLocal` values are captured by child ExecutionContexts. Restoring the parent value after a callback does not clear a detached task's captured ambient node; before the fix, the leased scope continued returning borrowed leases after its owning transaction had committed/disposed.

**Required target design (implemented):** mark the leased scope inactive at commit/rollback/disposal and reject later acquisition through stale ambient contexts before touching provider objects. Document that work intended to join the transaction must be awaited before the callback returns. AD-022 option A approved the internal guard.

### AV-018 — P2: Transaction cleanup must always release the connection lease

**Status: FIXED — VERIFIED CLOSED.** `DatabaseTransaction.DisposeAsync` attempts lease disposal even when provider transaction disposal throws; when both cleanup operations fail it surfaces an `AggregateException` containing the provider error first and the lease error second. `TransactionTests.DisposeAsync_releases_the_connection_lease_when_provider_transaction_disposal_fails` and `TransactionTests.DisposeAsync_preserves_both_exceptions_deterministically_when_transaction_and_lease_disposal_fail` assert one lease-disposal attempt and deterministic exception preservation. Main CI run [#48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654) passed.
**2026-12-12 revalidation:** both deterministic fault-injection disposal tests passed locally.

**Affected finding:** DBC-005.

**Why this is vetoed:** `DatabaseTransaction.DisposeAsync` disposes the provider transaction and then the owned lease sequentially. If provider transaction disposal throws, lease disposal is skipped and the connection pool resource can remain held.

**Required target design:** guarantee lease disposal in a `finally` path, preserve the primary exception, and retain secondary cleanup failures for diagnosis. Fault-injection tests must prove the lease is released exactly once even when provider disposal fails.


### AV-019 — P2: Every SQLite in-memory connection must be uniquely named and shared with its keeper

**Affected finding:** SQL-001.

**Why this is vetoed:** the driver documents support for both `:memory:` and `Mode=Memory`, but only the literal `:memory:` form is rewritten to a unique shared-cache data source. A named `Mode=Memory` source with the default private cache gives each operation a separate database; a shared-cache name reused by two Naravel connection definitions can also violate the documented isolation boundary.

**Required target design:** normalize every memory-mode definition to a unique internal named data source and shared cache for the keeper and operation connections, or explicitly reject unsupported configurations. Tests must prove persistence across leases and isolation across connection names.

### AV-020 — P2: Lock lease lifecycle must be deterministic and leak-free

**Status: IMPLEMENTED; independent stress proof remains.**

**Affected requirement:** renewed leases, lease-loss cancellation, disposal races, retry cleanup and high-contention callbacks.

**Required proof:** fake-clock/barrier tests cover renewal, loss, disposal and renewal/release failure cleanup. Repeat contention and interleaving tests 20 times and run independent review before changing status.

### AV-021 — P2: Queue reservations and reclaim must be token-atomic across reclaim-capable drivers

**Status: IMPLEMENTED; live and two-worker proof remain provider-gated.**

**Affected requirement:** two-worker reserve/reclaim, stale terminal operations, single reclaim and attempt-count increment.

**Required proof:** deterministic Memory/File/Database tests plus Redis live tests; tests must show exactly one winner and a stale worker cannot change the new holder. Redis and broker live provider suites remain env-gated.

### AV-022 — P2: Queue and lock lifecycle timing must use an injected clock

**Status: IMPLEMENTED.**

**Affected requirement:** Memory lock, lease renewal, blocking retry delay, queue reclaim and SQLite expiry.

**Implementation:** `TimeProvider` is injected into Memory locks/leases and reclaim-sensitive queue paths. SQLite stores and compares reservation expiry as UTC ticks in `ReservationExpiresAtTicks`.

### AV-023 — P2: Memcached must expose no lock, fencing or unique-job capability

**Status: VERIFIED CLOSED.**

**Affected requirement:** Memcached lock/fencing/unique-job/queue reservation removal.

**Implementation:** Memcached lock operations throw `NotSupportedException` with explicit messages; fencing reports `None`; queue coordination cannot fall back to an unfenced lock.

### AV-024 — P2: Broker-owned redelivery is not Naravel reclaim

**Status: NOT APPLICABLE.**

Kafka and RabbitMQ own delivery redelivery and acknowledgement. Naravel queue code does not reclaim or synthesize reservation state for broker deliveries, so AV-012-style reclaim findings do not apply to those brokers.


## Scope note — remaining package reviews (2026-11-09)

The reports for packages 11, 12 and 23–36 were completed after this veto register's original twenty-package scope. Their findings are tracked in `FINDINGS.md` and their package reports. They are not silently added as architecture vetoes: a new veto requires a separate principal-architect disposition and, where appropriate, an owner decision. Current status for AV-001 through AV-019 is in the register above; it supersedes the initial 2026-11-09 scope note.
