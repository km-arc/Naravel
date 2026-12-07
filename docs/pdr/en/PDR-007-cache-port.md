# PDR-007 — Cache port

Status: **Accepted 2026-10-04; implemented and verified 2026-10-05.** The owner approved the PDR and the concrete .NET design below. Implementation details and provider constraints are recorded here and in `docs/en/cache.md`.

**Superseded for Memcached locking (2026-11-26):** the historical decision below to ship `MemcachedLock` is no longer current. Under owner-approved PDR-026 / AD-023, `Naravel.Cache.Memcached` is cache-only; its lock type and registration are removed because release is not atomic. This amendment supersedes only Memcached lock support; Memcached cache-store support remains. Fencing is not implemented, and lease-loss cancellation remains cooperative.

**Superseded for the Memcached client and wire format (R36.1):** the original Enyim implementation details below are historical. Owner-approved PDR-027 replaces that client with Aerx 3.4.4, uses a provider-owned byte representation, and records the public API and registration changes.

## Context

The approved source is [km-arc/LaravelCacheNet](https://github.com/km-arc/LaravelCacheNet). Its public scope includes cache values, `Remember`, per-user/per-tenant key scoping, tag-based invalidation and locks. It also contains a Queue implementation, but Naravel already has `Naravel.Queue`; that code must not be copied.

Naravel.Foundation already provides the shared manager, named-store registry, runtime `Extend`, configuration reload invalidation and driver disposal needed by Cache. Config collections use the repo-wide `Stores` key (PDR-005).

Two source defects must not be carried into the port:
- `RedisCacheStore.FlushAsync` can default to `scanPattern = "*"`, potentially deleting keys outside the Cache namespace.
- The source manager builds a case-sensitive name map, unlike Foundation's case-insensitive configuration and registry behavior.

## Accepted decision

### Packages and ownership

- `Naravel.Cache` owns the public cache and lock contracts, options/managers, memory implementations, `TaggedCacheStore` and `ScopedCacheStore`.
- `Naravel.Cache.Redis` owns Redis cache and lock implementations and references the already centrally managed `StackExchange.Redis` dependency.
- `Naravel.Cache.Memcached` owns the Memcached cache-store implementation and references `EnyimMemcachedCore`; keep this dependency opt-in so users of Cache or Redis do not pull it in. Under PDR-026, the package does not provide a lock implementation.
- Add all three runtime projects and the Cache test project to `Naravel.slnx`; add every new package version only to `Directory.Packages.props`.

The historical port plan listed `ICacheStore`, `ICacheLock`, `MemoryCacheStore`, `MemoryLock`, `RedisCacheStore`, `RedisLock`, `MemcachedCacheStore`, `MemcachedLock`, tagging and scoping. PDR-026 superseded only `MemcachedLock`; the current port keeps Memcached cache-store support and does not register a lock provider. Exclude `IQueueStore`, `QueueManager`, `QueueManager` tests and every other Queue behavior from the source.

### Managers and configuration

- `CacheOptions : ManagerOptions` and `CacheManager : Manager<ICacheStore, CacheOptions>` use `Cache:Default` and `Cache:Stores`.
- `LockManager : Manager<ICacheLock, CacheOptions>` is a separate manager using the same `CacheOptions`, `Default`, `Stores` and store names. This follows the source's `CacheManager`/`LockManager` public split without inventing another lock configuration section.
- Provider registration maps each configured store name into the cache registry and, where that provider supports locking, the lock registry. Cache-only custom drivers need not implement `ICacheLock`; lock access to a store without a lock implementation must fail clearly.
- Preserve the source's useful call shapes (`Store(name)`, `ForUser(scope)`, `Tags(...)`, `RememberAsync`, and named lock operations) where they fit the .NET async/cancellation conventions. Prefer direct driver injection for default use and managers for runtime store selection, matching Foundation/PDR-003.
- Store names are case-insensitive. New-store registration is at startup; changes to values in an existing section reload through Foundation. No reflection-based driver discovery or duplicate manager/cache implementation.

Example configuration:

```json
{
  "Cache": {
    "Default": "memory",
    "Stores": {
      "memory": { "Driver": "memory", "Prefix": "naravel" },
      "redis": { "Driver": "redis", "ConnectionString": "localhost:6379", "Prefix": "naravel" },
      "memcached": { "Driver": "memcached", "Servers": "localhost:11211", "Prefix": "naravel" }
    }
  }
}
```

### Safety and behavior

- Redis key scans and flush must always be restricted to the configured store prefix. Never use a default `"*"` scan pattern. Tests must prove that flushing one configured Cache store cannot delete unrelated Redis keys or another prefix.
- Keep tag versioning rather than key enumeration so tagging works on Memory, Redis and Memcached. Document that old tagged values become unreachable but may remain allocated until expiry/eviction.
- Scope cache keys by an explicit caller-provided user/tenant identifier; do not infer identity from ambient HTTP state.
- Memory cache and locks are single-process only. The historical Memcached lock was not fully atomic on release and is no longer shipped; document Redis as the distributed-lock choice for critical sections, matching PDR-026.
- Redis values use `System.Text.Json`; memory stores typed objects in process; Memcached passes typed values through Enyim's configured transcoder. Document serialization compatibility and expiration behavior per provider.
- Memcached cannot flush a key prefix: `FlushAsync` clears the entire configured cluster. Document this destructive scope and direct callers to tag invalidation for scoped removal.
- Named Memory stores default to their store name as a prefix so the shared `IMemoryCache` does not make their keys overlap.
- Current implementation: tag version keys are treated as version `0` until the first flush. Reads and writes do not initialize them; flush atomically increments the version. The 2026-12-02 AD-005 amendment below replaces this unbounded-counter lifecycle with expiring random generation tokens.
- The original design shared one Enyim client across all configured Memcached stores and rejected differing normalized server lists. The owner-approved MCD-008 amendment below supersedes that topology constraint: each normalized topology gets an independent client group, while equal topologies may share.
- A null Memcached TTL is passed as zero expiration (the Memcached protocol's no-expiry value), not silently capped at 30 days.
- Enyim's current client exposes atomic increment/decrement only as synchronous methods. The provider may isolate these calls on the thread pool to preserve the async store contract; document that cancellation can prevent queued work but cannot interrupt a counter operation already in progress.
- Async I/O APIs accept `CancellationToken`; do not introduce sync-over-async APIs.

## Implementation and verification

The test suite covers `CacheManager`, `MemoryCacheStore`, `MemoryLock`, `ScopedCacheStore` and `TaggedCacheStore`, with no Queue tests. Foundation integration tests cover two names using the same driver type, runtime `Extend`, config reload of an existing store, unrelated reload stability, default selection and disposal. Provider tests cover configuration and prefix-bounded Redis flushing, plus Memcached configuration, key handling and TTL behavior. Verification evidence is tracked in [ROADMAP.md](../../../ROADMAP.md) and CI. Live Redis/Memcached integration was not run locally.

The bilingual Cache guides, parity tables, `AGENTS.md`, `PROGRESS.md`, README files and `CHANGELOG.md` document the implemented APIs and provider constraints. Full solution build and tests passed on 2026-10-05; live Redis/Memcached integration remains unverified.

## Alternatives considered

1. **Copy the source Queue implementation.** Rejected: duplicates `Naravel.Queue` and would create competing job/queue APIs.
2. **Use one Cache manager for both cache and locks.** Rejected: the approved source exposes distinct cache and lock contracts and managers; separate Foundation managers retain that separation while sharing options and store names.
3. **Put Redis/Memcached dependencies in the core package.** Rejected: users should opt into only the backend packages they use.
4. **Flush Redis with an unrestricted wildcard.** Rejected: it can delete unrelated application data; every scan must be prefix-bounded.
5. **Use case-sensitive store resolution.** Rejected: it conflicts with Foundation and .NET configuration conventions.

## Approval recorded

The owner approved the PDR on 2026-10-04, including separate `CacheManager` and `LockManager` sharing `Default`/`Stores`, the Memcached provider, serialization behavior and prefix-safe Redis flushing.

## Release disposition — AD-005

On 2026-12-01 the owner deferred tag-version metadata reclamation until after 0.3.0; this did not block the 0.3.0 tag. The implementation remained unchanged at release: each flushed tag could leave a non-expiring version key, so metadata can accumulate; expiring it without a safe lifecycle could make older live tagged values reachable again.

## Owner-approved amendment — AD-005 (2026-12-02)

The owner approves a positive additive `CacheOptions.MaxTaggedTtl` (`TimeSpan`), default 30 days. A tagged write without a TTL uses the cap; a TTL above it throws `ArgumentOutOfRangeException`. There is no 365-day maximum and no silent clamp. Tag versions are random GUID/ULID tokens, never counters. The version-key TTL is the current cap plus one day, refreshed on tagged reads and writes using current options so reload applies to the next operation. The behavior change is intentional: formerly unbounded tagged values now expire at the configured cap. Drivers unable to preserve the lifecycle reject tagged operations. R36.2 implements this for stores that support expiring string metadata.

## Owner-approved amendment — AD-006 (2026-12-02)

Register a shared `TimeProvider` with Cache DI, defaulting to `TimeProvider.System`, and inject it into production Cache paths that calculate expiry, lease deadlines, waits or retry windows. Preserve current public constructors; any direct-construction clock seam must be an additive overload and separately approved. Use wall-clock UTC only for externally meaningful timestamps and monotonic timestamps for elapsed time. Tests must inject a controllable provider through DI and cover expiry/deadline boundaries without real sleeps. This is assigned to R36.1 and does not change current behavior.

## Owner-approved amendment — MCD-003 (2026-12-02)

Across all drivers, counters are non-negative, decrement floors at zero, and increment overflow throws explicitly; Redis decrement uses atomic Lua. Memcached must use native async counter operations if available. If the pinned client has no async API, evaluate true non-blocking alternatives, including replacing the dependency, and record the choice; do not keep synchronous network calls behind `Task.Run`. Negative stored values and failed/out-of-range mutations are explicit errors. A shared contract-test base proves the behavior. This is R36.2.

**Release-specific owner amendment (2026-12-07):** Memcached counter operations are disabled for 0.4.0 because the pinned client cannot guarantee Add-only, TTL-bounded counter creation. Memory and Redis retain the counter contract. See the MCD-003 amendment in [OWNER-DECISIONS.md](../../audits/package-architecture/OWNER-DECISIONS.md) and the evidence in [PDR-027](PDR-027-architecture-hardening.md).

## Owner-approved amendment — MCD-008 (2026-12-02)

Use one Memcached client per normalized topology key, including sorted servers and authentication/protocol settings. Equal topologies share; different ones remain isolated. Use reference-counted ownership, exactly-once disposal and hot-reload-safe retirement. This is assigned to R36.2.

## Owner-approved amendment — AV-007 / CCH-007 (2026-12-02)

Provide one Meter and one ActivitySource for cache-store and lock operations, with tags limited to store name, operation and result. Never include keys, values, subjects, tokens or secrets. Limiter telemetry uses registered policy names; every other caller-provided name maps to the constant `unregistered`. A listener test with 1,000 distinct unregistered names must produce one series. This is assigned to R36.2.


## Architecture review veto — 2026-11-08 (post-Revert revalidation)

The approval recorded above remains historical and does not waive the following target-architecture requirements:

- **AV-001 — Flush isolation:** ordinary store/scope flush must never widen to a backing store, cluster or tenant outside the requested namespace. Memcached `FlushAll` is not an acceptable implementation of ordinary `ICacheStore.FlushAsync`; unsupported scoped invalidation must fail explicitly.
- **AV-002 — Lock and limiter correctness:** atomic token-checked release alone does not fence a stale holder that continues after lease expiry. Correctness-grade critical sections require enforceable fencing at the protected resource or an equivalent guarantee. Prefer one atomic backend-side rate-limit transition over a multi-await operation protected only by a fixed lease. A backend that cannot provide the required guarantee must not be represented as correctness-grade distributed coordination.
- **AV-003 — Tag metadata lifecycle:** tag versions require bounded reclamation that cannot make invalidated, still-live values visible again.
- **AV-004 — Non-blocking I/O:** synchronous Memcached network operations moved to ThreadPool workers are not a valid final async design.
- **AV-005 — Independent Memcached pools:** named stores must support different server pools; identical normalized topologies may share a client.
- **AV-007 — Safe telemetry:** Cache/Lock instrumentation must be provider-neutral and low-cardinality. Caller-controlled limiter names cannot be emitted as unbounded metric dimensions.
- **AV-008 — TTL precision:** positive TTLs must remain positive when encoded for Memcached; a positive sub-second TTL must be rounded up or rejected, never converted to no-expiry.

The explicit-zero `SetAsync` TTL behavior is **not** included as a veto pending owner decision AD-001; see [OWNER-DECISIONS.md](../../audits/package-architecture/OWNER-DECISIONS.md).

See [the architecture veto register](../../audits/package-architecture/ARCHITECTURE-VETOES.md). Related findings remain open pending separately approved remediation and required verification.

**Disposition of AV-001 for scope and store flush (2026-11-16):** the owner decided [AD-003](../../audits/package-architecture/OWNER-DECISIONS.md) as option A, with a real flush of only the requested scope. A scope flush now removes the keys under the scope's prefix through the optional `IPrefixFlushableCacheStore`, and a store that cannot do that (Memcached) makes the flush throw `NotSupportedException`. The Redis flush is complete-or-fail and never removes the keys of locks. This replaces the earlier decision above that Memcached `FlushAsync` clears the whole cluster and is only documented, for every flush that goes through `CacheManager`; `MemcachedCacheStore.FlushAsync` on the raw driver and the Memcached epoch question stay open as part of AV-001.

**Disposition of the raw Memcached flush (2026-11-18):** `MemcachedCacheStore.FlushAsync` no longer calls `FlushAll`. It throws `NotSupportedException`, so the line above that says Memcached `FlushAsync` clears the entire cluster no longer describes the package; no flush of any store clears a shared Memcached cluster. A separately named administrative flush is not provided, and the Memcached epoch question stays undecided.
