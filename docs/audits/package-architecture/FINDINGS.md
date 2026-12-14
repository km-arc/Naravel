# Package Audit Findings and Remediation Tracker

Latest full CI evidence baseline: `0a88c401c9dbe4ef453ea620fc13633670d288f7` ([main CI run #48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654)) passed. This reconciliation rechecks the Naravel.Database findings against that exact source and test tree; other package findings retain their individually recorded evidence baselines.

## State definitions

- `OPEN`: evidence recorded; no fix authorized or performed.
- `APPROVED FOR REMEDIATION`: owner explicitly authorized a separate fix task/PDR.
- `IN REMEDIATION`: approved fix is in progress on its own task/branch.
- `FIXED — WAITING VERIFICATION`: a change exists, but required tests/CI have not been proven green.
- `VERIFIED CLOSED`: regression tests and required CI/roadmap checks passed; evidence links are recorded.
- `ACCEPTED RISK`: owner explicitly accepted the risk and rationale is recorded.
- `DECIDED, NOT IMPLEMENTED`: the owner decided the behavior/remediation direction or explicitly deferred it, but no implementation is claimed.

An audit report does not itself fix a finding. A finding remains OPEN until the owner authorizes a separate remediation task. Never mark a finding closed merely because a commit exists.

A prior PDR approval is not a waiver from this architecture review. Items in the veto register below are not acceptable final-state trade-offs and must not be moved to ACCEPTED RISK solely because an older PDR or document described them as intentional. A veto can be superseded only by an explicit later architecture decision with a documented rationale; code changes still require regression tests and verification.

## Architecture vetoes

The following are vetoed as target architecture. Current evidence is reconciled against `main` at `235ea59`. AV-001, AV-004, AV-005, AV-007 through AV-010, and AV-013 through AV-018 are VERIFIED CLOSED. AV-003 and AV-012 retain architecture-level proof gaps; AV-008 / MCD-010 is closed on the owner's 20-run gate for positive `SetAsync` TTLs, with the full evidence and recurrence condition recorded below. AV-011 retains the owner-accepted case-folding limitation. AV-002 remains a P1 target-architecture risk because Redis failover can move fencing state backwards and protected resources must enforce fencing. AV-019 remains open. AV-006 was superseded by owner decision D-84.

| Veto ID | Severity | Required architectural outcome | Current status | Related findings |
|---|---:|---|---|---|
| AV-001 | P1 | Store/scope flush stays within its namespace; unsupported providers fail explicitly. | VERIFIED CLOSED for ordinary operations; optional Memcached admin flush/epoch remains undecided. | CCH-001, CRD-002, MCD-006 |
| AV-002 | P1 | Distributed locks must not claim correctness-grade exclusion without protected-resource fencing; unsafe Memcached lock provider removed under AD-023. | OPEN — fencing is implemented, but Redis failover can regress counters and the resource must enforce tokens. | CCH-004 (closed), MCD-007 (resolved by removal) |
| AV-003 | P2 | Tag metadata has a safe bounded lifecycle without resurrecting old values. | IMPLEMENTED; architecture-level lifecycle/stress proof remains open. | CCH-008 |
| AV-004 | P2 | No synchronous network I/O on request-path threads; unsupported Memcached counters do not perform I/O. | VERIFIED CLOSED — async Redis acquisition and native async Memcached operations; Memcached counters are unsupported. | RED-002, MCD-009 |
| AV-005 | P2 | Named Memcached stores support independent clusters and safely share/dispose clients for identical topologies. | VERIFIED CLOSED — topology registry and provider tests passed. | MCD-008 |
| AV-006 | P2 | Late resource disposal failures remain observable without unobserved background exceptions or skipped cleanup. | SUPERSEDED by owner decision D-84; the documented behavior is intentional. | FND-004 |
| AV-007 | P2 | Cache stores and locks expose low-cardinality operational telemetry without sensitive values. | VERIFIED CLOSED — bounded telemetry tests include 1,000 unregistered limiter names. | CCH-007 |
| AV-008 | P2 | Positive TTLs must not expire early because the provider truncates absolute expiry deadlines to whole seconds. | VERIFIED CLOSED for positive `SetAsync` TTLs on the owner's 20-run gate: 49247942116, 49248196078, 49248384927, 49248545437, 49248713381, 49248896588, 49249039835, 49249215496, 49249379464, 49249539533, 49249717344, 49249905745, 49250086173, 49250244270, 49250424919, 49250614937, 49250997575, 49251192862, 49251368958 and 49251541072. Both real-server tests passed, with 0 failures and 0 inconclusive attempts. Run #49236237558 failed once before test correction; its cause was not established. Diagnostics now report encoded expiry, elapsed time and server time; the veto reopens if a failure recurs. | MCD-010 | <!-- check:allow-count -->
| AV-009 | P2 | Batch dispatch recovers from partial publication; no planned member remains unreachable and pending. | VERIFIED CLOSED — durable dispatch state, atomic Redis registration, reconciliation and provider CI. | QUE-001, RQR-004 |
| AV-010 | P2 | Process-local queue coordination state has a bounded lifecycle without removing active gates. | VERIFIED CLOSED — PDR-028 reclaims empty Memory states and inactive File gates; dynamic stress/concurrency regressions passed locally. | MEM-001, FILE-002 |
| AV-011 | P1 | File queue names map beneath the configured root without traversal or logical aliasing. | PARTIALLY RESOLVED — traversal/reserved names are rejected; case-only aliasing remains ACCEPTED RISK (D-96). | FILE-001, FILE-007 |
| AV-012 | P2 | Reclaim-capable queue drivers reject non-positive visibility timeouts. | IMPLEMENTED; two-worker and required independent verification evidence remains open. | DBQ-001, FILE-004, RQR-001 |
| AV-013 | P2 | Unique-job owner metadata is bound to the lock lease; stale owners cannot affect newer metadata. | VERIFIED CLOSED — R37 deterministic fake-clock/barrier stale-owner tests cite AV-013. | QCO-001 |
| AV-014 | P2 | JSON-path updates encode JSON null as `null` on SQLite, MySQL and PostgreSQL. | VERIFIED CLOSED — `JsonText(null)`, four-dialect compile coverage, SQLite execution regression and main CI run [#48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654). | DBC-001 |
| AV-015 | P2 | Every insert path enforces dialect parameter limits after expansion. | VERIFIED CLOSED — final expanded binding-count guard and four-dialect limit/limit+1 regression coverage; main CI run [#48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654). | DBC-002 |
| AV-016 | P2 | Direct raw SQL rejects the reserved generated `@pN` marker namespace. | VERIFIED CLOSED — `DatabaseExecutor.Prepare` rejects reserved markers; direct `IDatabase` regression coverage and main CI run [#48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654). | DBC-003 |
| AV-017 | P2 | Ambient transaction scopes are invalidated at owner completion. | VERIFIED CLOSED — PR #328 and main database CI. | DBC-004 |
| AV-018 | P2 | Transaction cleanup always releases the owned connection lease. | VERIFIED CLOSED — fault-injection tests prove lease release and preservation of both cleanup failures; main CI run [#48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654). | DBC-005 |
| AV-019 | P2 | Every SQLite in-memory connection is uniquely named and shared with its keeper, or rejected. | OPEN. | SQL-001 |
| AV-020 | P2 | Lock lease lifecycle is deterministic and leak-free. | IMPLEMENTED; STRESS PROOF OPEN. | New R37 lease lifecycle |
| AV-021 | P2 | Reclaim and terminal queue operations are reservation-atomic across reclaim-capable drivers. | IMPLEMENTED; MULTI-WORKER PROOF OPEN. | New R37 queue reservation/reclaim |
| AV-022 | P2 | Lock and reclaim timing use injected clocks and SQLite stores expiry as UTC ticks. | IMPLEMENTED. | New R37 timing |
| AV-023 | P2 | Memcached exposes no lock, fencing, unique-job or reservation capability. | VERIFIED CLOSED. | New R37 Memcached capability removal |
| AV-024 | P2 | Kafka and RabbitMQ broker redelivery are not misrepresented as Naravel reclaim. | NOT APPLICABLE. | New R37 broker disposition |

Veto status is separate from finding lifecycle status: a linked finding can be closed while a broader veto remains open for its outstanding proof or residual risk. A veto is cleared only after its required design is implemented, regression tests and relevant CI pass, and verification evidence is recorded. Historical PDR approvals remain design history, not a waiver from the target architecture.

## Findings

| ID | Package | Severity | Finding | State | Evidence / report |
|---|---|---:|---|---|---|
| FND-001 | Naravel.Foundation | P2 | Configuration fingerprint collision | VERIFIED CLOSED — PR #244 fix; full CI run #42478727741 on PR #246 | [Report](reports/01-Naravel.Foundation.md) |
| FND-002 | Naravel.Foundation | P2 | Narrow sync Driver race remains while an in-flight async creation is being replaced by a sync factory (D-83) | ACCEPTED RISK — owner decision D-83 (2026-11-09) | [Report](reports/01-Naravel.Foundation.md) |
| FND-003 | Naravel.Foundation | P2 | Throwing lifetime callback can abort manager cleanup | VERIFIED CLOSED — PR #244 fix; full CI run #42478727741 on PR #246 | [Report](reports/01-Naravel.Foundation.md) |
| FND-004 | Naravel.Foundation | P2 | Late-created driver disposal errors are swallowed without diagnostics (AV-006) | ACCEPTED RISK — owner decision D-84 (2026-11-10) | [Report](reports/01-Naravel.Foundation.md) |
| CCH-001 | Naravel.Cache | P1 | Scoped flush clears the backing store beyond the scope (AV-001) | VERIFIED CLOSED — PR #299 fix (merge `0ae187f`); full CI [run 44049283760](https://github.com/km-arc/Naravel/actions/runs/44049283760) on PR #299 and [run 44053102520](https://github.com/km-arc/Naravel/actions/runs/44053102520) on `main`; the raw Memcached store flush was closed later as MCD-006 (PR #305) and the colon aliasing is CCH-009, ACCEPTED RISK | [Report](reports/02-Naravel.Cache.md) |
| CCH-002 | Naravel.Cache | P2 | Distinct tag sets can generate the same cache key | VERIFIED CLOSED — PR #361 length-prefixes tag/key boundaries; delimiter and reordered-tag regression tests passed in main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063). | [Report](reports/02-Naravel.Cache.md) |
| CCH-003 | Naravel.Cache | P2 | Production expiry/lock/rate-limit paths bypass TimeProvider | VERIFIED CLOSED — R36.1 PR #359 injects the shared DI `TimeProvider`; main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. | [Report](reports/02-Naravel.Cache.md) |
| CCH-004 | Naravel.Cache | P1 | Fixed 30-second rate-limit lock lease can expire mid-operation (AV-002) | VERIFIED CLOSED — PR #324 fix (merge `a1cf34b`, AD-002 step 1); full CI [run 45017816056](https://github.com/km-arc/Naravel/actions/runs/45017816056) on PR #324 and [run 45018345016](https://github.com/km-arc/Naravel/actions/runs/45018345016) on `main`; residual AV-002 remains open only for the general stale-holder/fencing limitation | [Report](reports/02-Naravel.Cache.md) |
| CCH-005 | Naravel.Cache | P3 | RememberAsync does not validate a null non-token factory | VERIFIED CLOSED — PR #369; `RememberAsync_rejects_null_factory_even_on_cache_hit` passed in main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063). | [Report](reports/02-Naravel.Cache.md) |
| CCH-006 | Naravel.Cache | DOC | Cache guide quickstart uses DateTime.UtcNow | OPEN | [Report](reports/02-Naravel.Cache.md) |
| CCH-007 | Naravel.Cache | P2 | Cache/Lock telemetry gap and unbounded caller-controlled limiter metric tags (AV-007) | VERIFIED CLOSED — R36.2 PR #361; bounded operation tags and the 1,000-name cardinality regression test passed in main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063). | [Report](reports/02-Naravel.Cache.md) |
| CCH-008 | Naravel.Cache | P2 | Per-tag version metadata has no safe bounded lifecycle (AV-003) | VERIFIED CLOSED — R36.2 PR #361 enforces `MaxTaggedTtl`, expiring version metadata and random generations; cap/reload tests passed in main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063). AV-003's broader lifecycle proof remains open in the veto register. | [Report](reports/02-Naravel.Cache.md) |
| CCH-009 | Naravel.Cache | P3 | Residual of AV-001: a key that contains the colon can reach an entry of a scope nested under the one it was written through (key `b:c` in scope `a`, key `c` in scope `a:b`) | ACCEPTED RISK — owner decision D-95 (2026-11-18) | [Report](reports/02-Naravel.Cache.md) |
| RED-001 | Naravel.Redis | P2 | FromConnectionString can collide with a configured implicit-prefixed name | OPEN | [Report](reports/03-Naravel.Redis.md) |
| RED-002 | Naravel.Redis | P2 | Synchronous first connection blocks the first caller (AV-004) | VERIFIED CLOSED — R36.1 PR #359 uses async-lazy acquisition and startup warm-up; lifecycle/cold-start tests and main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. | [Report](reports/03-Naravel.Redis.md) |
| RED-003 | Naravel.Redis | OBS | The raw connection string is retained by a long-lived factory closure | VERIFIED CLOSED — R36.1 PR #359 retains parsed options rather than the raw input string; `RedisManagerTests` and main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. Credentials necessarily remain in configuration/options and the multiplexer. | [Report](reports/03-Naravel.Redis.md) |
| CRD-001 | Naravel.Cache.Redis | P2 | Invalid Database configuration silently falls back to the connection default | OPEN | [Report](reports/04-Naravel.Cache.Redis.md) |
| CRD-002 | Naravel.Cache.Redis | P2 | Redis FlushAsync skips disconnected endpoints and may report success without flushing | VERIFIED CLOSED — PR #298 fix (merge `e196546`); full CI [run 44047290839](https://github.com/km-arc/Naravel/actions/runs/44047290839) on PR #298 and [run 44048059368](https://github.com/km-arc/Naravel/actions/runs/44048059368) on `main`; the same change stops the flush from removing lock keys | [Report](reports/04-Naravel.Cache.Redis.md) |
| CRD-003 | Naravel.Cache.Redis | P2 | Cancellation tokens are checked only before Redis I/O, not while awaiting it | OPEN | [Report](reports/04-Naravel.Cache.Redis.md) |

| MCD-001 | Naravel.Cache.Memcached | P2 | Generic value-type cache misses can be reported as hits | OPEN | [Report](reports/05-Naravel.Cache.Memcached.md) |
| MCD-002 | Naravel.Cache.Memcached | P2 | Failed cache writes can be reported as success (lock-provider part removed by R35) | VERIFIED CLOSED — Aerx adapter throws for unsuccessful write results; `Failed_memcached_store_results_are_not_reported_as_success` and main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. | [Report](reports/05-Naravel.Cache.Memcached.md) |
| MCD-003 | Naravel.Cache.Memcached | P2 | Unsigned Memcached counter semantics corrupt the signed `long` contract | CLOSED BY OWNER SCOPE DECISION (2026-12-07) — 0.4.0 disables Memcached counter methods; reads do not invoke native increments. Memory/Redis retain the counter contract; see MCD-003 amendment in OWNER-DECISIONS.md and PDR-027 | [Report](reports/05-Naravel.Cache.Memcached.md) |
| MCD-004 | Naravel.Cache.Memcached | P2 | Cancellation after async I/O starts does not cancel the caller's wait | OPEN | [Report](reports/05-Naravel.Cache.Memcached.md) |
| MCD-005 | Naravel.Cache.Memcached | P3 | Null nullable-integral values are stored as empty text and cannot be read | OPEN | [Report](reports/05-Naravel.Cache.Memcached.md) |

| MCD-006 | Naravel.Cache.Memcached | P1 | Store-level FlushAsync clears the entire shared Memcached cluster (AV-001) | VERIFIED CLOSED — PR #305 fix (merge `f1efc6f`); full CI [run 44296601517](https://github.com/km-arc/Naravel/actions/runs/44296601517) on PR #305 and [run 44298367304](https://github.com/km-arc/Naravel/actions/runs/44298367304) on `main`; a scope on Memcached was already refused by PR #299 | [Report](reports/05-Naravel.Cache.Memcached.md) |
| MCD-007 | Naravel.Cache.Memcached | P1 | Memcached lock release could delete a different owner's lock (AV-002) | VERIFIED CLOSED — resolved by provider removal under PDR-026 / AD-023; PR #343 (merge `6f565914c710c90d6383b055034a17cc7361de08`); `CacheManagerIntegrationTests.Redis_and_memcached_provider_registration_adds_configured_names_without_connecting`; main CI [run 45874555721](https://github.com/km-arc/Naravel/actions/runs/45874555721) ran on that merge and succeeded. This does not close AV-002's general stale-holder/fencing risk. | [Report](reports/05-Naravel.Cache.Memcached.md) |
| MCD-008 | Naravel.Cache.Memcached | P2 | All named Memcached stores are forced onto one server pool (AV-005) | VERIFIED CLOSED — R36.2 PR #361 registers one client per normalized topology; same-topology sharing and different-pool isolation tests passed in main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063). | [Report](reports/05-Naravel.Cache.Memcached.md) |
| MCD-009 | Naravel.Cache.Memcached | P2 | Synchronous counter I/O is queued onto the shared ThreadPool (AV-004) | CLOSED BY COUNTER REMOVAL — Memcached counter methods are unsupported in 0.4.0 and issue no network operations; see MCD-003 amendment in OWNER-DECISIONS.md | [Report](reports/05-Naravel.Cache.Memcached.md) |
| MCD-010 | Naravel.Cache.Memcached | P2 | Aerx whole-second expiry conversion can expire positive `SetAsync` TTLs early (AV-008) | VERIFIED CLOSED for positive `SetAsync` TTLs on the owner's 20-run gate: 49247942116, 49248196078, 49248384927, 49248545437, 49248713381, 49248896588, 49249039835, 49249215496, 49249379464, 49249539533, 49249717344, 49249905745, 49250086173, 49250244270, 49250424919, 49250614937, 49250997575, 49251192862, 49251368958 and 49251541072. Both real-server tests passed, with 0 failures and 0 inconclusive attempts. Run #49236237558 failed once before test correction; its cause was not established. Diagnostics report encoded expiry, elapsed time and server time; the veto reopens if a failure recurs. Counters remain unsupported under MCD-003. | [Report](reports/05-Naravel.Cache.Memcached.md) | <!-- check:allow-count -->
| MCD-011 | Naravel.Cache.Memcached | OBS | Explicit zero-TTL semantics differ between the Memcached adapter and CacheFake; public contract needs owner decision | VERIFIED CLOSED — the owner chose option A (AD-001, 2026-11-21); PR #319 fix (merge `aa01b45`); full CI [run 44899803013](https://github.com/km-arc/Naravel/actions/runs/44899803013) on PR #319 and [run 44900115376](https://github.com/km-arc/Naravel/actions/runs/44900115376) on `main` | [Report](reports/05-Naravel.Cache.Memcached.md) |

## Remediation log

The original package-audit branch made no runtime changes. Subsequent owner-authorized fixes and decisions are recorded in the finding states above with their PR, regression-test and CI evidence; unresolved verification gaps remain explicitly open.

## Owner decisions

See [OWNER-DECISIONS.md](OWNER-DECISIONS.md). MCD-011 was intentionally an observation, not a veto, until the owner defined the public zero-TTL contract; the owner did so on 2026-11-21 (AD-001, option A) and PR #319 implemented it.


## Naravel.Queue

| Finding | Package | Severity | Summary | State | Evidence |
|---|---|---:|---|---|---|
| QUE-001 | Naravel.Queue | P2 | BatchAsync can strand an unreachable, permanently pending batch after partial publish (AV-009) | CLOSED — R36.4 persists dispatch/member state, throws `PartialBatchDispatchException`, uses deterministic member IDs and runs an idempotent reconciler. PR #368 and CI run 47845163310 passed. No atomic cross-driver publication is claimed. | [Report](reports/06-Naravel.Queue.md) | <!-- check:allow-count -->
| QUE-002 | Naravel.Queue | OBS | Failed-job retry preserves BatchId and can be skipped by a cancelled/terminal batch; owner decision required | VERIFIED CLOSED — AD-010 clears `BatchId`; cancelled/finished-batch retry regression tests passed in main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063). | [Report](reports/06-Naravel.Queue.md) |
| QUE-003 | Naravel.Queue | OBS | In-memory batch callback failure is not retried although the guide's recovery statement is unqualified | OPEN | [Report](reports/06-Naravel.Queue.md) |
| QUE-004 | Naravel.Queue | OBS | Empty batches are accepted but have provider-dependent callback behavior | VERIFIED CLOSED — AD-011 rejects empty batches before repository registration; `EmptyBatchTests` passed in main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063). | [Report](reports/06-Naravel.Queue.md) |
| QUE-005 | Naravel.Queue | OBS | Queue runtime uses direct wall-clock reads/delays instead of injected TimeProvider | VERIFIED CLOSED — R36.1 PR #359 injects the shared DI `TimeProvider`; main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. | [Report](reports/06-Naravel.Queue.md) |

Owner decisions AD-009 through AD-013 are recorded in [OWNER-DECISIONS.md](OWNER-DECISIONS.md). No public API or runtime change is implied.


## Naravel.Queue.Memory

| Finding | Package | Severity | Summary | State | Evidence |
|---|---|---:|---|---|---|
| MEM-001 | Naravel.Queue.Memory | P2 | Static queue/lock entries and failed envelopes have no bounded reclamation lifecycle (AV-010) | VERIFIED CLOSED — PDR-028 replaces permanent dictionaries with reference-counted reclaimable state; dynamic probe and concurrent ack stress passed locally. | [Report](reports/07-Naravel.Queue.Memory.md) |
| MEM-002 | Naravel.Queue.Memory | P2 | All six driver operations ignore their CancellationToken | VERIFIED CLOSED — all public queue operations now check the token before work; R36 main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. | [Report](reports/07-Naravel.Queue.Memory.md) |
| MEM-003 | Naravel.Queue.Memory | DOC | Constructor XML incorrectly says state is private to one driver instance | VERIFIED CLOSED — constructor XML now documents sharing for instances with the same connection name; main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. | [Report](reports/07-Naravel.Queue.Memory.md) |


## Naravel.Queue.File

| Finding | Package | Severity | Summary | State | Evidence |
|---|---|---:|---|---|---|
| FILE-001 | Naravel.Queue.File | P1 | Queue-name sanitization allows path traversal outside the base root and collisions between distinct queue names (AV-011) | VERIFIED CLOSED — PR #293 fix (merge `6052441`); full CI [run 43751562401](https://github.com/km-arc/Naravel/actions/runs/43751562401) on PR #293 and [run 43752294489](https://github.com/km-arc/Naravel/actions/runs/43752294489) on `main`; the residual case FILE-007 is closed separately | [Report](reports/08-Naravel.Queue.File.md) |
| FILE-002 | Naravel.Queue.File | P2 | Static per-queue SemaphoreSlim gate table has no bounded reclamation lifecycle (AV-010) | VERIFIED CLOSED — PDR-028 removes a gate after the last borrower; dynamic probe stress passed locally and cross-worker exact-once tests remain intact. | [Report](reports/08-Naravel.Queue.File.md) |
| FILE-003 | Naravel.Queue.File | P2 | Failed/cancelled temporary writes can leave orphan .tmp files | OPEN | [Report](reports/08-Naravel.Queue.File.md) |
| FILE-004 | Naravel.Queue.File | P2 | Non-positive visibility timeout makes reservations immediately reclaimable | VERIFIED CLOSED — PR #311 fix (merge `191f32e`); full CI [run 44728779249](https://github.com/km-arc/Naravel/actions/runs/44728779249) on PR #311 and [run 44729742023](https://github.com/km-arc/Naravel/actions/runs/44729742023) on `main` | [Report](reports/08-Naravel.Queue.File.md) |
| FILE-005 | Naravel.Queue.File | P2 | Corrupt pending records are silently skipped; corrupt reserved records can stop queue polling | CLOSED — R36.4 adds atomic producer writes, collision-safe quarantine, bounded retention/cap and operator list/requeue/purge APIs. PR #368 and CI run 47845163310 passed. | [Report](reports/08-Naravel.Queue.File.md) | <!-- check:allow-count -->
| FILE-006 | Naravel.Queue.File | P2 | SizeAsync ignores its CancellationToken | VERIFIED CLOSED — PR #311 fix (merge `191f32e`); full CI [run 44728779249](https://github.com/km-arc/Naravel/actions/runs/44728779249) on PR #311 and [run 44729742023](https://github.com/km-arc/Naravel/actions/runs/44729742023) on `main` | [Report](reports/08-Naravel.Queue.File.md) |
| FILE-007 | Naravel.Queue.File | P2 | Residual of AV-011: two accepted queue names that differ only by letter case share one folder on a case-insensitive file system, and Windows reserved device names are accepted | VERIFIED CLOSED for the reserved device names — PR #308 fix (merge `76e5433`); full CI [run 44376790342](https://github.com/km-arc/Naravel/actions/runs/44376790342) on PR #308 and [run 44503258037](https://github.com/km-arc/Naravel/actions/runs/44503258037) on `main`; the letter-case half is ACCEPTED RISK — owner decision D-96 (2026-11-18) | [Report](reports/08-Naravel.Queue.File.md) |

Owner decision AD-014 is recorded in [OWNER-DECISIONS.md](OWNER-DECISIONS.md) (option A, decided on 2026-11-15). No path mapping or on-disk migration was performed by this audit; PR #293 changed the driver after the audit, and no folder was moved.


## Naravel.Queue.Database

| Finding | Package | Severity | Summary | State | Evidence |
|---|---|---:|---|---|---|
| DBQ-001 | Naravel.Queue.Database | P2 | Zero/negative visibility timeout can reclaim a live reservation immediately | VERIFIED CLOSED — PR #313 fix (merge `b491ccc`); full CI [run 44731949132](https://github.com/km-arc/Naravel/actions/runs/44731949132) on PR #313 and [run 44733452713](https://github.com/km-arc/Naravel/actions/runs/44733452713) on `main` | [Report](reports/09-Naravel.Queue.Database.md) |
| DBQ-002 | Naravel.Queue.Database | P2 | SizeAsync counts reserved/in-flight rows despite the ready+delayed contract | VERIFIED CLOSED — R36.4 `SizeAsync` sums ready and delayed only; shared queue-size contract tests and main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. | [Report](reports/09-Naravel.Queue.Database.md) |
| DBQ-003 | Naravel.Queue.Database | P2 | DatabaseJobEnqueuer persists a non-Database/default Connection contrary to PDR-023, misrouting chain/retry | CLOSED — R36.4 binds the enqueuer to the named Database store configuration, removes the override and fail-fast validates missing/non-Database selections. PR #368 and CI run 47845163310 passed. | [Report](reports/09-Naravel.Queue.Database.md) | <!-- check:allow-count -->
| DBQ-004 | Naravel.Queue.Database | DOC | SQLite package quickstart omits the required UTC-ticks converter | OPEN | [Report](reports/09-Naravel.Queue.Database.md) |
| DBQ-005 | Naravel.Queue.Database | OBS | PDR-012 SQL-script implementation record is stale; SQLite-only vs multi-provider DDL scope needs owner confirmation | RESOLVED BY OWNER DECISION AD-016 — PDR-012 now records the accepted SQLite-only development/test script and consumer-managed production migrations. | [Report](reports/09-Naravel.Queue.Database.md) |

Owner decisions AD-015 and AD-016 are recorded in [OWNER-DECISIONS.md](OWNER-DECISIONS.md). No runtime code, schema or public API was changed by this audit.


## Naravel.Queue.Redis

| Finding | Package | Severity | Summary | State | Evidence |
|---|---|---:|---|---|---|
| RQR-001 | Naravel.Queue.Redis | P2 | Non-positive visibility timeout can reclaim an active reservation immediately (AV-012) | VERIFIED CLOSED — PR #313 fix (merge `b491ccc`); full CI [run 44731949132](https://github.com/km-arc/Naravel/actions/runs/44731949132) on PR #313 and [run 44733452713](https://github.com/km-arc/Naravel/actions/runs/44733452713) on `main` | [Report](reports/10-Naravel.Queue.Redis.md) |
| RQR-002 | Naravel.Queue.Redis | P2 | SizeAsync ignores its CancellationToken and issues 11 Redis requests | VERIFIED CLOSED — PR #316 and PR #327 implement preflight cancellation, await already-sent commands, and expose ready/delayed sizing; regression tests and main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. | [Report](reports/10-Naravel.Queue.Redis.md) |
| RQR-003 | Naravel.Queue.Redis | OBS | Driver-native failed list has no public inspection or cleanup path; intentional DLQ vs duplicate storage requires owner choice | VERIFIED CLOSED — AD-018/PR #325 removed the unsupported duplicate native list; `IFailedJobStore` is the record of failed jobs. Main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. | [Report](reports/10-Naravel.Queue.Redis.md) |
| RQR-004 | Naravel.Queue.Redis | P2 | Batch hash and callback-recovery index are written separately; failure can leave an unreachable batch (AV-009) | VERIFIED CLOSED — R36.4 registers dispatch hash/index atomically with Lua and reconciles stale members; main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. | [Report](reports/10-Naravel.Queue.Redis.md) |
| RQR-005 | Naravel.Queue.Redis | OBS | Persistent batch index grows without retention and is fully scanned at every worker startup | VERIFIED CLOSED — AD-019/PR #326 adds explicit safe pruning and cursor-based scanning; main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. | [Report](reports/10-Naravel.Queue.Redis.md) |
| RQR-006 | Naravel.Queue.Redis | OBS | Cancellation after issuing a StackExchange.Redis command is not represented in the caller wait/result contract | VERIFIED CLOSED — AD-020 and PR #327 establish the preflight-only cancellation contract; already-sent commands are awaited. Main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. | [Report](reports/10-Naravel.Queue.Redis.md) |
| RQR-007 | Naravel.Queue.Redis | DOC | Redis Cluster unsupported by multi-key Lua scripts is not stated on the Redis Queue package page | OPEN | [Report](reports/10-Naravel.Queue.Redis.md) |

Owner decisions AD-018 through AD-020 are recorded in [OWNER-DECISIONS.md](OWNER-DECISIONS.md).


| QCO-001 | Naravel.Queue.Coordination | P2 | Unique-job owner metadata can overwrite/delete a newer lock owner's record (AV-013) | VERIFIED CLOSED — PR #363 removes the separate owner key and binds ownership to the lock lease; R37 adds deterministic stale-owner and barrier-held-release tests. | [Report](reports/13-Naravel.Queue.Coordination.md) |

Owner decision AD-021 is recorded in [OWNER-DECISIONS.md](OWNER-DECISIONS.md). No Cache API or runtime implementation change is implied.

| QEN-001 | Naravel.Queue.Encryption | OBS | Queue-specific Data Protection purpose lacks a persisted-key-ring cross-provider integration test | OPEN — TEST COVERAGE | [Report](reports/14-Naravel.Queue.Encryption.md) |

| DBC-001 | Naravel.Database | P2 | JSON-path update of JSON null throws before compilation on SQLite/MySQL/PostgreSQL (AV-014) | VERIFIED CLOSED — `QueryUpdateTests` covers SQLite/MySQL/PostgreSQL JSON-null encoding, SQL Server's explicit rejection and real SQLite execution (`Json_path_null_writes_json_null_without_clearing_the_column`); main CI run [#48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654) passed. | [Report](reports/17-Naravel.Database.md) |
| DBC-002 | Naravel.Database | P2 | InsertGetId does not enforce final expanded Raw binding count (AV-015) | VERIFIED CLOSED — `CompileInsertGetId` checks final bindings after expansion; `ParameterLimitTests.InsertGetId_enforces_the_parameter_limit_on_expanded_Raw_values` covers limit and limit+1 for all dialects; main CI run [#48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654) passed. | [Report](reports/17-Naravel.Database.md) |
| DBC-003 | Naravel.Database | P2 | Direct raw SQL does not reject reserved @pN marker collisions (AV-016) | VERIFIED CLOSED — `DatabaseExecutor.Prepare` rejects `@pN`; `QueryExecutionTests.Direct_raw_sql_rejects_reserved_parameter_markers_and_allows_other_names` covers direct API paths; main CI run [#48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654) passed. | [Report](reports/17-Naravel.Database.md) |
| DBC-004 | Naravel.Database | P2 | Detached child ExecutionContexts can retain a stale ambient transaction (AV-017) | VERIFIED CLOSED — AD-022 option A; PR #328 (merge `010b0d7eef8f71d87056c1dd11c5138c7299b841`); main CI run `46415126843` on `3107dfb751ede678dabefaf89153c02da1c98dd8` passed. The related regression cases passed in the Database TRX; the database matrix jobs succeeded. | [Report](reports/17-Naravel.Database.md) |
| DBC-005 | Naravel.Database | P2 | Provider transaction disposal failure can skip owned lease disposal (AV-018) | VERIFIED CLOSED — `DatabaseTransaction.DisposeAsync` releases the lease when provider disposal fails; `TransactionTests` fault-injection cases assert one release and deterministic preservation of both exceptions; main CI run [#48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654) passed. | [Report](reports/17-Naravel.Database.md) |
| DBC-006 | Naravel.Database | OBS | Transaction-bound Connection rejects aliases of the same default connection | VERIFIED CLOSED — PR #369 normalizes aliases inside transactions; transaction regression tests and main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. | [Report](reports/17-Naravel.Database.md) |
| DBC-007 | Naravel.Database | OBS | Multi-statement rollback failure masks the original statement failure | VERIFIED CLOSED — PR #369 preserves both failures in an `AggregateException`; regression tests and main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. | [Report](reports/17-Naravel.Database.md) |
| DBC-008 | Naravel.Database | OBS | DatabaseFake scalar conversion and cancellation diverge from production behavior | VERIFIED CLOSED — PR #369 aligns conversion and fake transaction cancellation; tests and main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. | [Report](reports/17-Naravel.Database.md) |

| SQL-001 | Naravel.Database.Sqlite | P2 | Named Mode=Memory connections are not normalized to unique shared-cache databases (AV-019) | OPEN | [Report](reports/18-Naravel.Database.Sqlite.md) |
| SQL-002 | Naravel.Database.Sqlite | DOC | English guide reports SQLitePCLRaw.lib.e_sqlite3 2.1.13 while central pin is 2.1.14 | VERIFIED CLOSED — the maintained Database guide and central pin both state 2.1.14. | [Report](reports/18-Naravel.Database.Sqlite.md) |

| EF-001 | Naravel.Database.EntityFrameworkCore | OBS | Using(DbContext) forwards listeners/query log only for concrete DatabaseService, not IDatabase decorators | VERIFIED CLOSED — PR #369 forwards observers through `IQueryObserverProvider`; main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. | [Report](reports/22-Naravel.Database.EntityFrameworkCore.md) |


## Findings added by the 2026-11-09 remaining-module review

| RQM-001 | Naravel.Queue.RabbitMQ | P1 | Retry/failure used to acknowledge the original before replacement publication, risking message loss | VERIFIED CLOSED — publish-confirm-before-ack in `ReplaceDeliveryAsync` (commit `ab5b896`, PR #322, merge `b121f50119e271d4649a03d3dc0b91531cd8b1b5`); all seven broker-backed cases passed in main CI run [#45021484416](https://github.com/km-arc/Naravel/actions/runs/45021484416) on that exact merge commit; see the report for every job result | [Report](reports/11-Naravel.Queue.RabbitMQ.md) |
| RQM-002 | Naravel.Queue.RabbitMQ | P2 | SizeAsync counts ready jobs but omits delayed jobs | CLOSED — R36.4 adds `GetSizesAsync` and defines `SizeAsync` as Ready + Delayed across shared contracts, with RabbitMQ snapshot semantics documented. PR #368 and CI run 47845163310 passed. | [Report](reports/11-Naravel.Queue.RabbitMQ.md) | <!-- check:allow-count -->
| KFK-001 | Naravel.Queue.Kafka | P2 | ConsumeException is returned as an empty queue and can stop StopWhenEmpty workers | FIXED — WAITING VERIFICATION — PR #369 propagates non-EOF `ConsumeException`; no focused regression test was found, so the error path is not yet verified by tests. | [Report](reports/12-Naravel.Queue.Kafka.md) |
| PGN-001 | Naravel.Pagination | OBS | Page result constructors retain caller-owned mutable item lists despite immutable wording | VERIFIED CLOSED — PR #369 snapshots input collections; `PaginatedTests` and main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. | [Report](reports/23-Naravel.Pagination.md) |
| PGE-001 | Naravel.Pagination.EntityFrameworkCore | P2 | Nullable cursor keys can produce predicates that skip SQL NULL rows on some providers | OPEN — PGE tests and PR CI run [#49235367480](https://github.com/km-arc/Naravel/actions/runs/49235367480) passed; later run [#49236237558](https://github.com/km-arc/Naravel/actions/runs/49236237558) failed once in the separate AV-008 Memcached expiry test before that test was corrected; its cause was not established. PGE-001 awaits owner merge. | [Report](reports/24-Naravel.Pagination.EntityFrameworkCore.md) | <!-- check:allow-count -->
| FSS-001 | Naravel.Filesystem | P2 | Local and non-expiring S3 URL generation does not escape reserved key characters | VERIFIED CLOSED — PR #369 escapes URL path segments; Local and S3 regression tests and main CI run [#48256044063](https://github.com/km-arc/Naravel/actions/runs/48256044063) passed. | [Report](reports/26-Naravel.Filesystem.md) |
| BRD-001 | Naravel.Broadcasting | P2 | Repeating Subscribe on the same presence connection can emit a duplicate MemberJoined event | OPEN | [Report](reports/33-Naravel.Broadcasting.md) |
| BRD-002 | Naravel.Broadcasting | P2 | Presence heartbeat timer does not follow a reloaded PresenceEntryTtl | OPEN | [Report](reports/33-Naravel.Broadcasting.md) |
| RTG-001 | Naravel.Routing | P2 | Fallback-created middleware instances have no disposal path | OPEN | [Report](reports/34-Naravel.Routing.md) |
| RTC-001 | Naravel.Routing.Cache | P2 | Cache-store recreation after reload can block before throttle StoreTimeout starts | OPEN | [Report](reports/35-Naravel.Routing.Cache.md) |
