# PDR-027 — Architecture hardening

## Native-first verdict

Use native .NET and provider primitives already present: `TimeProvider`, asynchronous I/O, atomic file moves,
provider-native atomic operations, and bounded `System.Diagnostics` instrumentation. Naravel-specific code is justified
only where it closes a correctness gap those primitives do not close. Do not add a dependency or imitate PHP mechanics.

**Status: ACCEPTED — owner-approved 2026-12-02.** This PDR records the final four-stage design. It authorizes the
decisions and planned compatibility changes below; it does not claim that any finding is implemented or released.
R36 targets 0.4.0. Preserve the published 0.3.0 tag and package artifacts.

## Scope and evidence

R36 tracks the architecture findings and decisions in
[OWNER-DECISIONS.md](../../audits/package-architecture/OWNER-DECISIONS.md) and
[FINDINGS.md](../../audits/package-architecture/FINDINGS.md). Before implementation, re-check current source, tests,
public API baselines, package metadata and provider registration. The four ordered work packages and their exact
`Touch:` boundaries are recorded in the corresponding stage files and ROADMAP.md.

## R36.1 — Foundations

No breaking public API changes. Additive optional configuration is allowed; document it in XML and
`PublicAPI.Unshipped.txt`.

1. **AD-006 / AD-012 — TimeProvider:** register shared Cache and Queue services, respect a host-supplied provider, and
   default to `TimeProvider.System`. Inject into time-dependent operations. Use `GetUtcNow()` for wall-clock values and
   monotonic timestamps for elapsed time. Preserve existing constructors.
2. **AD-004 — Redis initialization:** use an internal `Lazy<Task<IConnectionMultiplexer>>` in Redis-backed stores and
   drivers and await it in async operations. Preserve the manager-owned shared multiplexer per named connection. Discard
   faulted or cancelled tasks so a later call retries. Do not add `GetStoreAsync` or another public async resolution
   API. Use Foundation's existing async registry factory and `Manager.DriverAsync` internally. Add `ConnectOnStartup`
   warm-up (default `true`) and `FailFast` (default `false`); define startup failure and cancellation behavior.
3. **AD-007 — Redis secret retention:** resolve Redis settings from `IOptionsMonitor` at connect/reconnect time, build
   `ConfigurationOptions`, and avoid retaining a separate raw connection string in a registry closure. Credentials
   necessarily remain in process memory through the multiplexer/configuration provider. This is low priority; if not
   trivial, record the remaining behavior as **ACCEPTED RISK** and do not expand scope.

## R36.2 — Cache semantics

Compatibility changes are authorized under OD-09 and must be called out in `[Unreleased]` and the 0.4.0 migration
guide.

1. **AD-005 — Bounded tag lifetime:** add `CacheOptions.MaxTaggedTtl`, a positive `TimeSpan` defaulting to 30 days.
   A tagged write without a TTL uses the cap; a TTL above the cap throws `ArgumentOutOfRangeException` (no silent
   clamp). Tag versions are random GUID/ULID tokens, never counters. Version-key TTL is the current cap plus one day,
   refreshed on each tagged write using current options so reload applies on the next write. No maximum cap beyond a
   positive `TimeSpan` is imposed. Providers unable to preserve the lifecycle reject tagged operations explicitly.
2. **MCD-003 — Counter contract:** all Cache drivers expose non-negative counters; decrement floors at zero and
   increment overflow throws explicitly. Redis decrement uses atomic Lua. Memcached uses native async counters if the
   pinned client has them. Otherwise evaluate true non-blocking alternatives, including a dependency replacement, and
   record the choice here; do not retain `Task.Run` around synchronous network calls. Use one shared contract-test base
   inherited by drivers.
3. **MCD-008 — Memcached topologies:** one client per normalized topology key, including sorted servers and
   authentication/protocol settings. Equal topologies share; different ones stay isolated. Use reference-counted,
   exactly-once disposal and hot-reload-safe retirement.
4. **AV-007 / CCH-007 — Telemetry:** provide one Meter and ActivitySource for cache-store and lock operations. Tags are
   limited to store name, operation and result; never emit keys, values, subjects, tokens or secrets. Limiter labels
   come only from registered policies; every other name maps to the constant `unregistered`. A test with 1,000 distinct
   unregistered names must produce one series.

## R36.3 — Locks

The owner authorizes a direct redesign of `ICacheLock`; unlike earlier proposals, this is not an optional-interface
compatibility path. This is a deliberate 0.4.0 breaking change under OD-09.

1. **AD-021 / QCO-001 — Atomic unique-job ownership:** owner token is `messageId + deliveryAttempt` or a nonce with
   explicitly documented per-message uniqueness semantics. Lock value, owner token and fencing counter update
   atomically. Redis uses Lua and hash-tagged keys; Memory uses an internal lock. The unique-job gate removes its
   separate mutable owner key. If token option B cannot be implemented safely, use backend-atomic Lua/in-memory
   ownership updates (option A); do not ship a split, racy update.
2. **AD-002 step 5 — Resource-side fencing:** the lock contract exposes owner token, fencing token and cooperative
   loss cancellation. A protected resource must atomically reject tokens not greater than its last accepted token.
   Redis asynchronous replication/failover can move the fencing counter backwards; state this limitation explicitly
   and recommend a database sequence where hard monotonicity is required. Dynamic lock names can cause permanent
   counter-key growth; document it. Memcached fencing is unsupported and must fail explicitly.
3. Cooperative cancellation is not fencing for a resource that does not enforce the token. Preserve this caveat in
   core docs, affected package pages and release notes.

## R36.4 — Queue

1. **AD-009 — Partial batch recovery:** persist batch/member `Dispatching` state before dispatch, use deterministic
   member IDs, and mark the batch dispatched after publication. On partial failure throw
   `PartialBatchDispatchException` with batch identity and member states. Provide an idempotent reconciler and
   `ReconcileAsync(batchId)`; do not claim atomic publication across arbitrary drivers.
2. **AD-015 — Database connection binding:** the connection name comes only from the Database store configuration
   under `NaravelQueue:Stores`; remove separate connection override/default-store behavior. Add
   `AddNaravelDatabaseEnqueuer(storeName)`. The no-argument registration uses the default only when it is a Database
   store, otherwise fails fast. Multiple Database stores require an explicit name.
3. **FILE-005 — Atomic File queue writes and quarantine:** producer writes use a same-volume temporary file followed
   by `File.Move` before quarantine is added. Then move corrupt/null pending or reserved files into
   `{queue}/quarantine/` with collision-safe names, safe warnings, a metric, configured size/retention, and operator
   list/requeue/purge operations. Never rescan quarantine or expose payloads/secrets.
4. **RQM-002 — Queue size:** add `GetSizesAsync` with Ready, Delayed and nullable Reserved counts. Define `SizeAsync`
   consistently as Ready + Delayed for every driver. RabbitMQ's value is an approximate, non-atomic snapshot.
5. Add shared contract tests for cross-driver decisions. Service-backed tests run in CI whenever services are
   configured.

## Compatibility, tests and release notes

OD-09 permits breaking changes on the 0.x line when recorded in `CHANGELOG.md`. R36 is planned for 0.4.0: describe
breaking changes and migration steps in `docs/migration/0.3-to-0.4.md`; do not present planned behavior as already
shipped. Each implementation must update the relevant English guide, NuGet package page, XML documentation and
unshipped API baseline. Do not edit shipped API baselines to make analyzers pass. No new dependency is approved unless
an accepted PDR explicitly authorizes it.

Tests must prove observable contracts, including shared cross-driver behavior, failure paths, reloads, cancellation,
and provider limitations. Never log payloads, secrets, keys or owner tokens.

## Rejected alternatives

- Adding a new public async Cache store resolver for Redis initialization: rejected; use existing internal async
  resolution paths and stop if they prove insufficient.
- Silently clamping tagged TTLs: rejected; over-cap TTL is an explicit argument error.
- Using incrementing tag generations: rejected; expired/recreated generations could expose invalidated values.
- Keeping synchronous Memcached counter I/O behind `Task.Run`: rejected as not truly async.
- Keeping a separate Cache key for unique-job ownership: rejected because owner updates race with lease changes.
- Claiming fencing from lease cancellation alone: rejected; the protected resource must validate tokens atomically.
- Quarantining a possibly partial producer write: rejected; producer placement must first be atomic on the same volume.
- Claiming RabbitMQ size is a transactional snapshot: rejected.

## Approval

The owner approved PDR-027 and the R36 plan on 2026-12-02, including the amendments in this record. No additional
PDR approval gate remains for R36.1–R36.4. This approval does not authorize pushing, PR creation, version changes,
tagging or publishing as part of this documentation-only planning pass.
