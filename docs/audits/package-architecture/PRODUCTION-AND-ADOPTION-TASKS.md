# Naravel Production Hardening, Security & Adoption Task List

Baseline audited: upstream `main` at commit `af127f6` (`VersionPrefix = 0.3.0`, containing breaking `0.4.0` `[Unreleased]` work).

This action list captures the verified bugs, resource leaks, security and multi-node gaps, release-hygiene blockers, and ecosystem investments required for Naravel to run reliably in production, stay secure by default, and achieve wide adoption across the `.NET` community.

> **Audit tracker sync note:** Several high-severity findings in [FINDINGS.md](FINDINGS.md) and [ARCHITECTURE-VETOES.md](ARCHITECTURE-VETOES.md) are already resolved in `af127f6` source code (including `DBC-001`–`DBC-005`, `SQL-001`, `CCH-002`, `CRD-001`, `MCD-001`/`MCD-002`/`MCD-004`/`MCD-005`/`MCD-010`, `FILE-003`, `DBQ-002`, `QUE-002`, `QUE-004`, `RQR-004`, `BRD-001`, `BRD-002`, `RTG-001`, `RTC-001`, and `QCO-001`). Those resolved items are excluded from code work below and tracked only under tracker reconciliation in P2.

---

## Priority 0 (P0) — Data Correctness, Silent Failures, Concurrency & Resource Leaks

These defects cause silent data loss, corrupted state, leaked hosts/semaphores, or false-positive empty reads under load.

- [x] **Fix `RedisCacheStore.DecrementAsync` wiping key TTL** (`src/Naravel.Cache.Redis/RedisCacheStore.cs`)
  - **Root cause:** `DecrementWithFloorScript` executes `redis.call('SET', KEYS[1], next)` without preserving the existing TTL (`KEEPTTL`), whereas `IncrementWithExpiryScript` sets `PEXPIRE`. Any key written with a TTL loses its expiration and lives indefinitely after `DecrementAsync`.
  - **Fix:** Capture `PTTL` (or use `SET ... KEEPTTL` on Redis 6+ / preserve positive `pttl > 0` via `PEXPIRE`) inside `DecrementWithFloorScript`. Add a Redis integration check verifying TTL preservation across `DecrementAsync`.
  - **Status (`0.4.0`):** `DecrementWithFloorScript` now reads `PTTL` and preserves positive expiry via `SET KEYS[1] next 'PX' pttl`. Live Redis integration test remains to run under CI services.

- [x] **Fix `MemcachedTopologyRegistry` sync-over-async host creation race and locking mismatch** (`src/Naravel.Cache.Memcached/MemcachedTopologyRegistry.cs`)
  - **Root cause:** `GetOrCreate` invokes `_entries.GetOrAdd(key, _ => CreateEntry(topology))`, where `CreateEntry` blocks via `host.StartAsync().GetAwaiter().GetResult()`. Two concurrent callers missing `_entries` can both build and start separate `IHost` instances, leaking the losing `IHost` (and its socket pool). In addition, `Dispose`/`DisposeAsync` take `lock (_entries)` on a `ConcurrentDictionary` while `GetOrCreate` reads/inserts lock-free.
  - **Fix:** Synchronize topology initialization per normalized key (e.g., `Lazy<Entry>` or async initialization gate + disposal of any unstored entry) and remove the inconsistent lock-on-`ConcurrentDictionary` pattern with an explicit `_disposed` guard.

- [x] **Fix `KafkaQueueDriver.PopAsync` swallowing `ConsumeException` as an empty queue** (`src/Naravel.Queue.Kafka/KafkaQueueDriver.cs`, finding `KFK-001`)
  - **Root cause:** `PopAsync` catches `ConsumeException` and returns `null`, making broker outages, ACL/auth failures, or missing topics indistinguishable from an idle queue and causing `StopWhenEmpty` workers to exit silently.
  - **Fix:** Treat only genuine EOF/no-message conditions as `null`; propagate terminal/fatal `ConsumeException` failures (or classify transient vs fatal errors explicitly and log/metric failures) and document retry/DLQ semantics for poisoned payloads.

- [ ] **Bound and reclaim static driver state in `MemoryQueueDriver` and `FileQueueDriver`** (`src/Naravel.Queue.Memory/MemoryQueueDriver.cs`, `src/Naravel.Queue.File/FileQueueDriver.cs`, findings `MEM-001`, `FILE-002`, `AV-010`)
  - **Root cause:** `MemoryQueueDriver` stores unbounded process-wide static `Queues`, `Locks`, and `Failed` collections (with no read/prune path on `Failed`), and `FileQueueDriver` stores an unbounded static `QueueGates` `SemaphoreSlim` dictionary that is never pruned or disposed.
  - **Fix:** Scope `MemoryQueueDriver` state via explicit named store registry/instance lifecycle with bounded retention or teardown APIs, and bound/reclaim idle `FileQueueDriver` queue gates safely (`Dispose` lifecycle).

- [x] **Honor `CancellationToken` consistently in `MemoryQueueDriver`** (`src/Naravel.Queue.Memory/MemoryQueueDriver.cs`, findings `MEM-002`, `MEM-003`)
  - **Root cause:** Every method on `MemoryQueueDriver` except `GetSizesAsync` ignores its `CancellationToken`, and the class XML documentation still incorrectly states that queue state is private to a single driver instance.
  - **Fix:** Check `cancellationToken.ThrowIfCancellationRequested()` at the start of all queue operations and update `MEM-003` XML documentation to match actual sharing semantics.

- [ ] **Fix nullable cursor key predicates skipping SQL `NULL` rows** (`src/Naravel.Pagination.EntityFrameworkCore/PaginationQueryableExtensions.cs`, `src/Naravel.Pagination.EntityFrameworkCore/CursorKeys.cs`, finding `PGE-001`)
  - **Root cause:** SQL comparisons (`column > @value` / `column < @value`) evaluate to `UNKNOWN` for `NULL`, skipping null rows across pages and causing `CursorKeys.Encode` to fail when cursor columns hold null values.
  - **Fix:** Either validate/reject nullable cursor sort keys explicitly with a clear diagnostic, or generate provider-aware null-safe lexicographic keyset predicates (`IS NULL` / `IS NOT NULL` tie-breaking) and handle null edge encoding.

- [x] **Validate non-null `factory` eagerly in `CacheStoreExtensions.RememberAsync`** (`src/Naravel.Cache/CacheStoreExtensions.cs`, finding `CCH-005`)
  - **Root cause:** `RememberAsync(..., Func<Task<T>> factory, ...)` does not guard `ArgumentNullException.ThrowIfNull(factory)`, so a `null` factory succeeds on cache hits and crashes with `NullReferenceException` only on cache misses.
  - **Fix:** Guard `factory` immediately on entry in all `RememberAsync` overloads.

- [x] **Preserve original exception on rollback failure in `DatabaseExecutor.NonQueryManyAsync`** (`src/Naravel.Database/DatabaseExecutor.cs`, finding `DBC-007`)
  - **Root cause:** An exception during internal rollback in `NonQueryManyAsync` masks the primary SQL or commit exception instead of matching `DatabaseTransaction.DisposeAsync` / savepoint exception aggregation.
  - **Fix:** Catch rollback failures around the error path and surface the original failure (or `AggregateException` preserving the root exception).

- [ ] **Verify and standardize in-memory batch callback failure behavior** (`src/Naravel.Queue/Batching/`, finding `QUE-003`)
  - **Root cause:** Verify and align failure propagation when `Then`/`Catch`/`Finally` callbacks throw under in-memory batch execution versus persistent repositories (`RedisBatchRepository`, `DatabaseBatchRepository`), ensuring failed callbacks remain observable and retry-safe rather than silently swallowed or leaving inconsistent completion flags.

---

## Priority 1 (P1) — Security Hardening, Multi-Node Scale & Cluster Readiness

These items close injection/smuggling vectors, Redis Cluster failures, latency bombs under backlog, and multi-node operational footguns.

- [x] **Fix unescaped storage URLs and S3 key normalization (`FSS-001`)** (`src/Naravel.Filesystem/Drivers/LocalStorageDriver.cs`, `src/Naravel.Filesystem/Drivers/S3StorageDriver.cs`)
  - **Root cause:** `GetUrlAsync` interpolates storage paths without segment URL-escaping (`Uri.EscapeDataString` per segment). Characters like `?`, `#`, `%`, and spaces break URLs or allow query/fragment injection in un-signed URLs. Also verify S3 key path normalization matches `LocalStorageDriver` traversal guards.
  - **Fix:** Escape path segments cleanly with `Uri.EscapeDataString` while preserving `/` separators, and unify path-segment validation across Local and S3 drivers.
  - **Status (`0.4.0`):** `GetUrlAsync` segment escaping via `Uri.EscapeDataString` is implemented and covered by unit tests in both `LocalStorageDriver` and `S3StorageDriver`.

- [ ] **Fix Redis Cluster `CROSSSLOT` failure in `RedisBatchRepository` (`RQR-007`)** (`src/Naravel.Queue.Redis/RedisBatchRepository.cs`)
  - **Root cause:** `RedisQueueDriver` properly uses `{queue}` hash tags, but `RedisBatchRepository` executes multi-key Lua scripts (`RegisterScript`, `RegisterDispatchScript`) across `netqueue:batches:{id}` and `netqueue:batches:index`, which hash to different slots and throw `CROSSSLOT` on Redis Cluster.
  - **Fix:** Co-locate sharded keys under a cluster-safe hash tag design (or split batch registration and partitioned index tracking cleanly without cross-slot multi-key Lua calls), and document cluster key layout.

- [x] **Add bounded batching to `RedisQueueDriver.PopScript` (`ZRANGEBYSCORE LIMIT`)** (`src/Naravel.Queue.Redis/RedisQueueDriver.cs`)
  - **Root cause:** `PopScript` selects `ZRANGEBYSCORE` with no `LIMIT` on both delayed and reserved sorted sets. Under a backlog of tens of thousands of delayed or expired jobs, a single `PopAsync` runs unbounded Lua `cjson.decode`/`cjson.encode` iterations, blocking the single-threaded Redis server.
  - **Fix:** Bound migration per `PopAsync` call with `LIMIT 0 <batchSize>` (e.g., 64–256 items per pop) so delayed promotion and expiry reclaim remain bounded O(1)/bounded-batch latency under spike loads.

- [ ] **Replace unpaginated `SMEMBERS` on batch index and add automated pruning scheduling (`RQR-005`)** (`src/Naravel.Queue.Redis/RedisBatchRepository.cs`, `src/Naravel.Queue/Batching/BatchReconcilerHostedService.cs`)
  - **Root cause:** `GetDispatchingBatchIdsAsync`, `ResumePendingCallbacksAsync`, and `PruneFinishedAsync` call `SMEMBERS` on the global batch index set, and pruning only runs if users manually invoke `PruneFinishedAsync`.
  - **Fix:** Use `SSCAN` iteration (or separate an active/dispatching set from historical batches) and add optional bounded periodic pruning in `BatchReconcilerOptions` / `BatchReconcilerHostedService`.
  - **Status (`0.4.0`):** `RedisBatchRepository` index lookups (`GetDispatchingBatchIdsAsync`, `ResumePendingCallbacksAsync`, `PruneFinishedAsync`) now use `database.SetScan(_index)` (`SSCAN`); automated periodic pruning in `BatchReconcilerHostedService` remains open.

- [x] **Reduce `TaggedCacheStore` sequential round-trips and tag-generation write races** (`src/Naravel.Cache/Tagging/TaggedCacheStore.cs`)
  - **Root cause:** `BuildKeyAsync` performs sequential per-tag `TryGetAsync` + non-atomic `SetAsync` on cache miss, and `SetAsync` calls `BuildKeyAsync` and then loops over `_tags` a second time to re-read and refresh every tag version key. Under concurrent `FlushAsync`, a non-atomic generation bootstrap can race or cost `2N + 1` round-trips per write.
  - **Fix:** Deduplicate tag version reads within `SetAsync`, batch/parallelize independent tag lookups where supported, and document/harden tag-generation TTL monotonicity (and keep `AD-005` bounded tag metadata growth documented or capped).
  - **Status (`0.4.0`):** Consolidated `BuildKeyAsync` so `SetAsync` reuses tag versions read during key building instead of looping over `_tags` twice; optional batch/CAS hardening for concurrent `FlushAsync` remains follow-up work.

- [ ] **Fail fast or refuse Memcached stores in `CacheRateLimiter` and `Naravel.Routing.Cache`** (`src/Naravel.Cache/RateLimiting/CacheRateLimiter.cs`, `src/Naravel.Routing.Cache/CacheThrottleStore.cs`)
  - **Root cause:** In `0.4.0`, Memcached intentionally throws `NotSupportedException` on `IncrementAsync`. However, neither `CacheRateLimiter` nor `AddNaravelSharedThrottle` validates store capability at registration/construction, and `CacheThrottleStore` XML docs still advertise Memcached compatibility.
  - **Fix:** Expose an explicit capability/validation check (or check at DI setup/first resolution with a clear configuration exception explaining why Memcached is unsupported for atomic counters) and update `CacheThrottleStore` remarks.

- [ ] **Prevent lazy configured vs `FromConnectionString` prefix collision in `RedisManager` (`RED-001`)** (`src/Naravel.Redis/RedisManager.cs`)
  - **Root cause:** Configured `Redis:Stores` entries are not registered in `_registry` until first `Connection(...)` access, allowing an intervening `FromConnectionString` digest to collide with an un-accessed configured store name/digest prefix.
  - **Fix:** Reserve normalized store prefixes/names for all configured stores at construction/reload time (using hashed suffixes rather than raw truncation when avoiding collisions).

- [ ] **Strengthen CI security & verification gates** (`.github/workflows/ci.yml`, `tests/Naravel.Queue.Encryption.Tests`)
  - **Fix 1 (`QEN-001`):** Add an integration test exercising `Naravel.Queue.Encryption` with persisted DPAPI/key-ring rotation across a simulated producer/worker boundary in CI.
  - **Fix 2:** Change `.github/workflows/ci.yml` `check-doc-names.py` step from report-only to `--strict` once current findings are cleared.
  - **Fix 3:** Evaluate `Aer.Memcached` upstream maintenance/security exposure (`CHANGELOG.md` CVE pin overrides for `MessagePack` and `OpenTelemetry`) and either plan an owned lightweight Memcached RESP/text protocol driver or formally mark `Naravel.Cache.Memcached` experimental/deprecated if upstream stays unmaintained.

- [ ] **Harden `BroadcastHub` cancellation vs error handling and concurrency diagnostics** (`src/Naravel.Broadcasting/BroadcastHub.cs`)
  - **Root cause:** Verify `OnDisconnectedAsync` / group-removal cleanup preserves `OperationCanceledException` vs benign transport teardown (`BRD-003` boundary) and investigate/resolve the parallel test runner hang documented in `docs/audits/package-architecture/` (`D-124`/`D-125` regarding `BroadcastHub`/SignalR test isolation) so CI does not rely on `--disable-parallelization` quirks.

- [ ] **Document and enforce multi-node resource fencing patterns (`AV-002` / `AD-002` step 5)** (`docs/en/cache.md`, `docs/en/queue-coordination.md`, `Naravel.Database`)
  - **Root cause:** Cooperative `LostToken` cancellation stops cooperative handlers, but non-cooperative work after lease loss still needs resource-side fencing token checks (`CacheLockLease.FencingToken`).
  - **Fix:** Ship a small, first-class EF Core / SQL Server / PostgreSQL / Redis optimistic-fencing helper (or documented extension/recipe) showing how handlers enforce monotonically increasing `FencingToken` at the protected write boundary.

---

## Priority 2 (P2) — Contract Consistency, Documentation Sync & 0.4.0 Release Readiness

These items polish API/fake consistency, fix stale docs/comments, and unblock a clean `0.4.0` NuGet release.

- [x] **Normalize connection alias matching inside `DatabaseService` transactions (`DBC-006`)** (`src/Naravel.Database/DatabaseService.cs`)
  - **Root cause:** `Connection(null)` vs `Connection("main")` inside an active transaction compares raw strings rather than resolved canonical connection names, rejecting valid aliases to the active transaction's connection.
  - **Fix:** Resolve the default connection name before comparing against the active transaction scope.

- [x] **Fix `DatabaseFake` type-conversion and cancellation parity (`DBC-008`)** (`src/Naravel.Database/Testing/DatabaseFake.cs`)
  - **Root cause:** `DatabaseFake` uses `Convert.ChangeType` instead of Naravel's `ValueConverter.Convert<T>` (failing for `Guid`, `DateOnly`, `TimeOnly`, enums, and nullable primitives), and `FakeTransaction.CommitAsync`/`RollBackAsync` and `StreamAsync` do not consistently check `CancellationToken`.
  - **Fix:** Route `DatabaseFake` scalar conversion through `ValueConverter.Convert<T>` and check `cancellationToken.ThrowIfCancellationRequested()` in `FakeTransaction` and `StreamAsync`.

- [x] **Make `Paginated<T>`, `SimplePaginated<T>`, and `CursorPaginated<T>` items tamper-resistant (`PGN-001`)** (`src/Naravel.Pagination/Paginated.cs`, `src/Naravel.Pagination/SimplePaginated.cs`, `src/Naravel.Pagination/CursorPaginated.cs`)
  - **Root cause:** Constructors store caller-passed `IReadOnlyList<T>` directly without a read-only wrapper/defensive copy, allowing post-construction mutation of the backing `List<T>` or `T[]`.
  - **Fix:** Wrap or copy incoming items into an immutable/read-only view (`ReadOnlyCollection<T>` or defensive array + `Array.AsReadOnly`) while preserving zero-allocation fast path for arrays/read-only wrappers where safe.

- [x] **Preserve `IDatabase` decorator query listeners in `DbContextQueryExtensions.Using` (`EF-001`)** (`src/Naravel.Database.EntityFrameworkCore/DbContextQueryExtensions.cs`)
  - **Root cause:** `database.Using(context)` checks `database is DatabaseService`, bypassing custom `IDatabase` decorators or losing registered query listeners/logging hooks.
  - **Fix:** Introduce an internal/explicit listener-forwarding capability or route through `IDatabase` abstractions without requiring concrete `DatabaseService`.

- [ ] **Add `JsonSerializerOptions` constructor / keyed-DI parity to `MemcachedCacheStore`** (`src/Naravel.Cache.Memcached/MemcachedCacheStore.cs`)
  - **Root cause:** `RedisCacheStore` accepts `JsonSerializerOptions? serializerOptions` for Native AOT / custom serialization, whereas `MemcachedCacheStore` still hardcodes `JsonSerializerOptions.Default` and suppresses `IL2026`/`IL3050`.
  - **Fix:** Add an optional `JsonSerializerOptions? serializerOptions = null` parameter (preserving binary/source compatibility cleanly before `0.4.0` freeze) matching `RedisCacheStore`.

- [x] **Fix stale XML docs and package metadata comments**
  - `src/Naravel.Queue.Database/QueueSchema.cs`: Update `SqliteScript` XML summary to include `QueueBatchesMembers` alongside `QueueJobs`, `QueueFailedJobs`, and `QueueBatches`.
  - `src/Naravel.Routing.Cache/CacheThrottleStore.cs`: Remove the obsolete claim that Memcached works with `IncrementAsync` (`0.4.0` throws `NotSupportedException`).

- [ ] **Reconcile audit & decision trackers with `af127f6`** (`docs/audits/package-architecture/FINDINGS.md`, `ARCHITECTURE-VETOES.md`, `OWNER-DECISIONS.md`)
  - **Fix:** Close out the items already implemented in `af127f6` (`DBC-001`–`005`, `SQL-001`, `CCH-002`/`003`/`007`/`008`, `CRD-001`, `MCD-*`, `RED-002`/`003`, `FILE-003`, `DBQ-002`, `QUE-002`/`004`/`005`, `QCO-001`, `RQR-004`, `BRD-001`/`002`, `RTG-001`, `RTC-001`, and `AV-003`–`AV-009`, `AV-013`–`AV-019`) with commit references so contributors and security reviewers have an accurate view of remaining work.

- [ ] **Execute `0.4.0` release checklist and publish `Naravel.Templates`** (`Directory.Build.props`, `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt`, `CHANGELOG.md`, `README.md`)
  - [x] Bump `<VersionPrefix>0.4.0</VersionPrefix>` in `Directory.Build.props` and template package pin in `templates/Naravel.Templates/content/naravel/.template.config/template.json`.
  - [x] Move all `PublicAPI.Unshipped.txt` entries into `PublicAPI.Shipped.txt` so `check-api-shipped.py` passes cleanly.
  - [x] Finalize `CHANGELOG.md` `[0.4.0]` header and document implemented `0.4.0` fixes.
  - [ ] Run `.NET 10` CI build + full test suite (`dotnet restore/build/test`), verify `docs/migration/0.3-to-0.4.md`, publish all 37+ packages **including `Naravel.Templates`** to `nuget.org`, and remove the "not on nuget.org yet" caveat in `README.md`.

---

## Priority 3 (P3) — Wide .NET Adoption, Native AOT, Ecosystem & Path to 1.0

Code correctness alone is not enough for widespread adoption; `.NET` teams choose frameworks for **zero-friction onboarding, AOT/Minimal API ergonomics, observability, and trust in API stability**.

- [ ] **Decouple `Dapper` and deliver first-class Native AOT / Trimming (`IsAotCompatible` + `IsTrimmable`)** (`src/Naravel.Database/`, `src/Naravel.Queue/`, `docs/en/trimming-aot.md`)
  - **Why it drives adoption:** Modern cloud-native `.NET 10` microservices, AWS Lambda/Azure Functions, and container workloads increasingly require trimming and Native AOT. Currently `Dapper` blocks trimming (28 ILC warnings in `Naravel.AotSmoke`), and `JobTypeRegistry` still depends on reflection conventions unless explicit source/manual mappings are wired.
  - **Action:**
    1. Replace `Dapper` reflection mapping in `Naravel.Database` with pure `DbDataReader` / optional lightweight source generator (or move Dapper support into an opt-in adapter package) so `Naravel.Database` has zero reflection on hot paths and passes trimming/AOT cleanly.
    2. Provide an opt-in `[NaravelJob]` source generator in `Naravel.Queue` to auto-register `JobTypeRegistry` aliases and `JsonSerializerContext` metadata without runtime reflection.
    3. Enable `<IsTrimmable>true</IsTrimmable>` and `<IsAotCompatible>true</IsAotCompatible>` on core packages and fail CI on any new analyzer warning in `Naravel.AotSmoke`.

- [ ] **Add built-in ASP.NET Core HealthChecks & Operational Observability Starter (`Naravel.HealthChecks` or module extensions)**
  - **Why it drives adoption:** Production `.NET` platforms require `/healthz` and `/readyz` readiness probes plus OpenTelemetry dashboards. Currently users must hand-roll `IHealthCheck` implementations against Redis, Queue databases, RabbitMQ/Kafka, and Storage drivers.
  - **Action:** Ship lightweight `IHealthCheck` integrations (`AddNaravelHealthChecks()` / per-provider `IHealthChecksBuilder` extensions) covering Redis, Memcached, Database, Queue backlog/stale-batch detection, and Storage, plus a drop-in Grafana / OpenTelemetry Collector dashboard JSON under `samples/`.

- [ ] **Provide turnkey multi-provider EF Core Queue migration bundles and PostgreSQL/MySQL/SQL Server recipes** (`src/Naravel.Queue.Database/`, `templates/Naravel.Templates/`)
  - **Why it drives adoption:** `0.4.0` introduces schema changes (`UniqueOwnerToken`, `ReservationId`, `QueueBatchesMembers`) and `QueueSchema.SqliteScript` only covers SQLite dev setup.
  - **Action:** Provide tested migration/DDL scripts or `DbContext` model-configuration recipes for PostgreSQL (Npgsql), SQL Server, and MySQL/MariaDB—explicitly including UTC date conversion notes and recommended polling indexes—plus a `docker-compose.yml` + full end-to-end sample in `templates/Naravel.Templates` / `samples/` (ASP.NET Core Minimal API + Worker + Postgres + Redis).

- [ ] **Re-run and automate `0.4.0` performance benchmarks** (`docs/en/benchmarks.md`, `benchmarks/`)
  - **Why it drives adoption:** `docs/en/benchmarks.md` currently cites a `2026-10-28` baseline from before atomic `CacheRateLimiter` (`0.3.0`) and `0.4.0` Redis/Queue changes, and explicitly leaves the rate-limiter benchmark stale.
  - **Action:** Re-run BenchmarkDotNet across `Naravel.Database`, `Naravel.Cache` (Memory + Redis + atomic rate limiter), `Naravel.Queue`, `Naravel.Events`, and `Naravel.Routing`, comparing against Dapper/EF Core/StackExchange.Redis/System.Threading.RateLimiting to back Naravel's "Laravel's simplicity with .NET's speed" claim with current numbers.

- [ ] **Establish a `1.0.0` API Freeze & Adoption Narrative** (`README.md`, `docs/en/`, `ROADMAP.md`)
  - **Action:**
    1. After `0.4.0` settles in real projects, publish a brief **0.5 / 1.0 API Stability Commitment** (no breaking public signature changes once `1.0.0` ships; clear SemVer deprecation policy).
    2. Upgrade `Naravel.Templates` interactive quickstart so a developer goes from `dotnet new install Naravel.Templates` -> `dotnet new naravel` -> working API + Queue worker + Tests in under 2 minutes with zero external dependencies, and optionally selects Postgres + Redis + HealthChecks cleanly.
    3. Clarify production readiness transparently in `README.md`: list which modules are Battle-Ready vs Preview (e.g., `Memcached` due to upstream `Aer.Memcached` maintenance, `Kafka` offset/DLQ semantics) so teams adopt the rock-solid core confidently without surprises.

---

## Verification & Governance Gate

Because no `.NET` SDK is installed in this audit workspace, compile/test execution must run in CI or locally with `.NET 10`:

1. **Governance checks (can run locally with Python 3):**
   - `/usr/bin/python3 roadmap/check.py`
   - `python3 .github/scripts/check-doc-names.py --strict`
   - `python3 .github/scripts/check-package-versions.py`
   - `python3 .github/scripts/check-template-pins.py`
   - `python3 .github/scripts/check-publish-gates.py`
   - `python3 .github/scripts/check-image-pins.py`
2. **Full build, API compatibility, AOT smoke & service integration tests:**
   - `dotnet restore Naravel.slnx && dotnet build Naravel.slnx -c Release && dotnet test Naravel.slnx -c Release`
   - Run the CI `services` workflow (Redis, Redis Cluster if added for `RQR-007`, Memcached, RabbitMQ, Kafka, PostgreSQL, MinIO/S3, Mailpit) and `Naravel.AotSmoke` + `consumer-smoke.py`.
