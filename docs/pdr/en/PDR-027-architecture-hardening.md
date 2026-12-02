# PDR-027 — Architecture hardening

## Native-first verdict

Use the native .NET and provider primitives already present: `TimeProvider`, asynchronous I/O, explicit provider
capabilities, atomic file moves, and bounded `System.Diagnostics` instrumentation. Naravel-specific code is justified
where it closes a correctness gap those primitives do not close by themselves. Do not add a dependency or imitate PHP
mechanics.

**Status: Draft; owner approval is required before implementation.** The owner has recorded the individual behavioral
and architecture decisions referenced below. This PDR organizes their implementation scope; it does not claim that any
finding is fixed or authorize unresolved public API shapes.

## Scope and evidence

R36 addresses the architecture findings and decisions recorded in
[OWNER-DECISIONS.md](../../audits/package-architecture/OWNER-DECISIONS.md) and
[FINDINGS.md](../../audits/package-architecture/FINDINGS.md). The decision records and PDR amendments are the selected
direction; implementation must re-check current source, tests, public API baselines, and provider registration before
changing behavior. The paths below identify the implementation areas; the owner decision records describe the verified
current behavior and remaining constraints.

AD-008 establishes R36 as the only roadmap stage for this remediation. R36.1, R36.2, and R36.3 are ordered work
packages within that stage, not additional roadmap stages.

## R36.1 — No new public API

1. **AD-006 — Cache time:** register a shared `TimeProvider` for Cache, defaulting to `TimeProvider.System`, and inject
   it into production paths that calculate expiries, deadlines, waits, or retry windows. Preserve current public
   constructors. Use UTC wall-clock time for externally meaningful timestamps and monotonic time for elapsed
   measurements. Source area: `src/Naravel.Cache/`.
2. **AD-012 — Queue time:** register a shared `TimeProvider` through Queue DI, respecting a host-provided instance and
   using `TimeProvider.System` only as the default. Inject it into time-dependent Queue and provider paths without
   breaking existing constructors. Source areas: `src/Naravel.Queue/` and queue-provider projects.
3. **AD-007 — Redis secret retention:** after an implicit connection opens successfully, stop retaining its raw
   connection string in the factory closure; preserve retry after a failed open. Never expose the string in names,
   logs, exceptions, or telemetry. Keep the existing named-connection sharing and manager ownership. Source area:
   `src/Naravel.Redis/`.
4. **MCD-003 — Memcached counters:** explicitly fail on mutation failure, negative stored values, or unsigned values
   outside the `long` range; preserve negative-amount rejection and Memcached's decrement floor at zero. Document the
   provider-specific floor without changing the shared cache contract. Source area: `src/Naravel.Cache.Memcached/`.
5. **MCD-008 — Memcached topology:** allow separate normalized server topologies for named stores; share a client only
   for equal normalized topologies. Reload retires only the affected topology, and each client is disposed once after
   its dependent stores retire. Source area: `src/Naravel.Cache.Memcached/`.
6. **FILE-005 — Corrupt File queue records:** move malformed or unreadable pending and expired-reserved records to a
   discoverable quarantine location, treating JSON `null` as invalid. Use a same-volume atomic move; if the configured
   layout cannot guarantee it, stop and revise the design. Diagnostics must not expose payloads or secrets. Source
   area: `src/Naravel.Queue/`.
7. **RQM-002 — RabbitMQ size:** count ready plus delayed work in `SizeAsync`; describe the result as an approximate
   snapshot, not an atomic cross-queue count. Source area: `src/Naravel.Queue.RabbitMQ/`.

These are behavior changes, but do not add public API. The regression tests must cover the selected contracts; tests
requiring Redis, RabbitMQ, or Memcached must run in CI whenever the corresponding services are configured. Update the
English user-facing documentation and `[Unreleased]` changelog with any observable compatibility change.

## R36.2 — Additive and separately PDR-gated API

1. **AD-004 — Redis initialization:** use lazy asynchronous connection establishment per named Redis connection and an
   additive asynchronous resolution path for Cache/Queue consumers. Preserve one manager-owned multiplexer per named
   connection and sharing across consumers. Do not synchronously connect during registration or ordinary synchronous
   resolution. Exact method names/signatures and the behavior of existing synchronous access require a focused,
   owner-approved implementation PDR before code. Source area: `src/Naravel.Redis/` and its Cache/Queue consumers.
2. **AD-005 — Tagged cache lifetime:** require finite tagged-value lifetimes through `MaxTaggedTtl`; use random
   generation tokens, a retention margin, and refresh on tagged writes so expiration cannot make invalidated live
   values reachable. Specify the option's public shape and behavior for null or over-limit TTLs in a focused,
   owner-approved implementation PDR before code. Source area: `src/Naravel.Cache/`.
3. **AD-009 — Partial batch dispatch:** retain the existing `BatchAsync` contract and add a typed exception carrying
   batch identity and per-member dispatch states. Durable reconciliation must publish or terminally account for every
   member; do not claim atomic publication across arbitrary drivers. Approve the exception name and members in a
   focused PDR before code. Source area: `src/Naravel.Queue/`.
4. **AD-015 — Database queue identity:** bind each database enqueuer to the exact named Database connection owning its
   context/table and persist that identity, rather than an unrelated dispatch/default override. Verify worker follow-up
   and retry routing. Source area: the Database queue provider and `src/Naravel.Queue/`.
5. **AD-021 — Unique-job lease ownership:** prefer an additive Cache-lock capability that atomically binds an opaque
   caller-supplied owner token to the lease; Memory and Redis are in scope, not Memcached. If a PDR-backed feasibility
   review proves that unsafe for either provider, use the approved backend-atomic lock/owner-metadata fallback and
   record the evidence first. Keep shipped `ICacheLock` unchanged; approve exact public names/signatures before code.
   Source area: Cache lock implementations and Queue coordination.
6. **AV-007 / CCH-007 — Cache/Lock telemetry:** add provider-neutral, bounded metrics and activities. Dimensions must
   never include cache keys/values, subjects, lock tokens, credentials, connection strings, or arbitrary
   caller-controlled limiter names. Any policy label must come from an explicitly bounded source. Approve the exact
   additive surface in a focused PDR before code. Source areas: Cache and RateLimiter.

Each item requires its own focused implementation decision/PR where it introduces a distinct API or behavior. Add
shared contract tests for cross-driver behavior, document released-behavior changes, and update the applicable
`PublicAPI.Unshipped.txt` plus XML documentation for each approved new public API. Do not edit shipped baselines to
make implementation checks pass.

## R36.3 — Resource-side fencing

**AD-002 step 5 / AV-002:** add the optional `IFencedCacheLock` capability for Redis and Memory. Keep `ICacheLock`
unchanged and do not require custom drivers to implement fencing. A fencing token is protective only when the
protected resource atomically rejects stale tokens. Specify interface members, token lifecycle, and a resource-side
validation contract before implementation. Lease-loss cancellation remains cooperative and non-fencing for resources
that do not enforce this check. Source area: Cache locks and resource adapters.

## Compatibility, tests, and release notes

This work targets a 0.x package line, where OD-09 permits a breaking change only when it is explicitly recorded in
`CHANGELOG.md`. Each implementation must identify whether it changes released behavior, update the relevant
`docs/en/` and NuGet package pages, and state provider-specific limitations. Add shared contract tests for decisions
that define cross-driver behavior. Service-backed tests must be environment-gated locally and enabled in CI when the
service is configured. Do not log payloads, secrets, keys, or ownership tokens.

## Rejected alternatives

- Adding members to shipped `ICacheLock`, `ICacheStore`, or `IQueueDriver` for optional behavior: rejected in favor of
  additive capabilities or overloads.
- Blocking synchronous Redis connection establishment on request paths: rejected; resolution must have an async path.
- Expiring tag counters without a bounded value lifetime and safe generation-retention proof: rejected.
- Treating Memcached decrement underflow as signed arithmetic: rejected; preserve the provider's floor-at-zero
  semantics and make it explicit.
- Silently dropping corrupt queue files or claiming atomic quarantine across volumes: rejected.
- Describing RabbitMQ ready/delayed counts or fencing tokens as stronger than their actual guarantees: rejected.

## Approval gate

The owner-approved decisions establish direction, not implementation completion. API shapes called out above remain
separately gated. Approval of this PDR is required before implementation; it does not authorize version bumps, tags,
publishing, or changes outside the stage `Touch:` paths.
