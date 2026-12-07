# PDR-012 — Queue completion A

**Native-first verdict:** .NET hosted services, cancellation, channels, and provider-native acknowledgements are the baseline. Naravel should add only durable queue operations and consistent cross-driver behavior that these primitives do not provide; it should not replace the native hosting model.

Status: **Approved 2026-10-06.** RabbitMQ.Client 7.x async migration is pre-approved by OD-02 for R07 only; verify the exact package version before changing central package management.

## Context

R07 completes operational gaps in the existing Naravel.Queue implementation: permanent-failure handling, reclaim attempt accounting and timeouts, persistent batches, worker controls, RabbitMQ's async API, observability, and a testing fake. The design must preserve R00's explicit job-alias registry and the Manager/driver ownership recorded in PDR-006. Queue middleware for uniqueness, overlap and rate limiting remains R08; encrypted jobs remain R18.

Laravel surface: failed-job provider and retry/forget operations, batches, worker controls, and queue job attempt/timeout behavior. Native baseline: `BackgroundService`, `CancellationToken`, `Activity`/`Meter`, and each broker's acknowledgement and visibility primitives.

## Proposed decision

### Ergonomic registration and dispatch

Keep the existing manager/driver model and expose one additive builder entry point rather than another resolver:

```csharp
services.AddNaravelQueue(configuration, queue => queue.AddRedis());
services.AddNaravelQueueWorker();
await dispatcher.DispatchAsync(new SendInvoice(invoiceId), cancellationToken);
```

The exact builder and dispatcher names require API review against the current registration surface before implementation. The common registration-and-dispatch path must remain at no more than three user-code lines; existing provider-specific registration must continue to work during migration or be documented as a pre-1.0 breaking change.

### Failed jobs

Introduce `IFailedJobStore` with persistent Database and Redis implementations and an in-memory implementation for tests. A terminal job failure is recorded with an idempotent failure ID, the original serialized envelope, alias, connection, queue, attempts, and failure details. Use the R00 alias registry; never resolve a CLR type from stored payload data. Record before acknowledging/removing the source reservation, accepting at-least-once behavior across the non-transactional broker/store boundary.

Provide `RetryAsync(id)`, `RetryAllAsync`, `ForgetAsync(id)`, and `FlushAsync`. Retry republishes to the original connection and queue using the R00 envelope and removes the failed record only after successful publication. `RetryAllAsync` processes records independently; partial success is reported and a failed publication leaves its record available. Forget removes one record; Flush removes all failed records but does not dispatch them. All storage and dispatch APIs are async and cancellable.

### Attempts and timeouts

A first delivery has `Attempts == 1`. Every reclaimed reservation increments `Attempts` before redelivery. Contract tests must cover the first delivery and repeated reclaim boundaries. After `MaxAttempts` deliveries/reclaims, the worker routes the job to permanent failure handling instead of retrying indefinitely.

Add nullable virtual `Job.Timeout`; null uses the worker default. The effective execution timeout is the smaller non-null value of job and worker timeout. A timeout cancels the job token and follows the normal attempt/failure policy; it must not silently acknowledge a job as successful. At startup, fail configuration when a store's visibility timeout is below the worker's default timeout. Also warn when visibility timeout is below the maximum configured job timeout plus a configurable safety margin. Do not promise cancellation of user code that ignores its token.

### Persistent batches

Add `IBatchRepository` with Database and Redis implementations. Persist batch identity, pending/succeeded/failed counts, `AllowFailures`, cancellation state, and callback execution state. `CancelAsync` prevents not-yet-started batch jobs from running; already running jobs are not force-aborted. Without `AllowFailures`, the first failure prevents remaining undispatched jobs and marks the batch failed; with it, remaining jobs continue and the batch is terminal when all have settled.

Database schema changes are never applied automatically at startup or service registration. Ship SQL scripts for the queue tables and an opt-in schema helper restricted to development/test use; production schema changes remain application-managed.

Persist callback aliases and typed payloads, not delegates. Register typed then/catch/finally callbacks in an explicit alias registry; no type-name lookup or reflection from stored data. Persist callback progress before/after invocation so recovery is possible, and document callbacks as at-least-once across a process crash; callback implementations must be idempotent. Tests must recreate the repository and prove state survives.

### Worker controls

Add `StopWhenEmpty`, `MaxJobs`, `MaxRuntime`, and `Rest` to worker options. `StopWhenEmpty` exits after an empty poll; `MaxJobs` bounds completed reservations per run; `MaxRuntime` stops taking new work once elapsed while allowing the active job its configured cancellation/timeout behavior; `Rest` is the delay after an empty poll before polling again. Defaults preserve current continuous-worker behavior. `CancellationToken` remains the immediate host-shutdown signal.

### RabbitMQ, observability, and fake

Migrate the RabbitMQ provider to RabbitMQ.Client 7.x async APIs, remove the single-channel lock and all sync-over-async, and preserve ack/release/fail semantics. Check current supported 7.x package metadata before editing `Directory.Packages.props`; do not add another dependency.

Use `Meter` named `Naravel.Queue` with processed, failed and retried counters plus a processing-duration histogram. Use `ActivitySource` named `Naravel.Queue`; add nullable `traceparent` and `tracestate` fields to the message envelope without changing or removing existing fields, then restore them when processing. Envelopes written before these fields existed must still deserialize; pin that compatibility with a pre-change envelope regression test. Metric tags must remain low-cardinality and exclude job IDs and payload data.

Add `Naravel.Queue.Testing` with a Fake supporting `AssertDispatched<T>` and `AssertChained`. It must exercise the same public dispatch contract without starting a broker or worker.

## Dependencies and boundaries

No new dependency is approved beyond the RabbitMQ.Client 7.x migration already authorized by OD-02. Keep provider projects optional and package versions centralized. Do not implement R08 middleware, R18 encryption, events/mail adapters, custom cryptography, reflection-based job activation, or a replacement for `BackgroundService`.

## Verification required after approval

Add focused Memory tests for worker controls, timeout cancellation and one-based attempt exhaustion; a pre-change envelope deserialization regression test; SQLite tests for failed-job retry and batch persistence; SQL scripts and opt-in development/test schema-helper tests; Redis tests for persistent stores; and the existing env-gated R01 RabbitMQ contract suite for the async migration. Verify that no `.GetAwaiter().GetResult()` remains in the RabbitMQ project. Add MeterListener and fake assertions, extend queue benchmarks, update EN/FA queue docs, parity tables, changelog, and the stage checklist. Run the full solution verification and `roadmap/check.py`. Report skipped external services as NOT RUN, not as passing.

## Alternatives considered

1. **Use hosted services alone for failed jobs and batches.** Rejected for these operations: hosting does not persist failure records, retry intent, or batch state across process restarts.
2. **Store CLR type names or delegates in serialized records.** Rejected by OD-07 and because delegates/type resolution are unsafe and brittle across deployments; use explicit aliases and typed callback registries.
3. **Retry a failed job on the current default connection.** Rejected; it can change routing after configuration changes. Preserve the original connection and queue from the envelope.
4. **Treat timeout as proof that user code stopped.** Rejected; cancellation is cooperative. Report timeout and apply queue retry/failure rules without claiming forced termination.
5. **Keep RabbitMQ.Client 6.x synchronous APIs behind async wrappers.** Rejected; it preserves blocking and channel-lock problems instead of completing the approved async migration.
6. **Exactly-once callback execution across crashes.** Rejected as an unsupported guarantee without a transaction shared by callback side effects and the repository. Persist progress and specify at-least-once/idempotent callbacks.

## Approval

Owner approved this proposal on 2026-10-06. The failed-record delivery semantics, one-based attempt count, timeout/visibility policy, batch failure and callback behavior, worker-control defaults, metric contract, fake API, and quickstart are approved for R07 implementation. The owner-approved clarifications are: startup error when visibility timeout is below the worker default; warning when it is below maximum job timeout plus margin; additive nullable trace fields with a pre-change-envelope regression test; and no automatic DDL, with SQL scripts and an opt-in development/test schema helper.

## Owner decisions — implementation record

This section records the implementation and tests found in the repository. It does not add or imply owner approval beyond the approval stated above.

a. **NOT IMPLEMENTED across all drivers.** `JobContext.Attempt` presents the initial attempt as 1, and Database, File, and Redis increment stored attempts on expired reservation reclaim. Kafka and RabbitMQ broker redelivery do not persist an increment to the envelope, and there is no test proving one-based attempt values on broker redelivery. Evidence: `src/Naravel.Queue/Jobs/JobContext.cs:25`, `src/Naravel.Queue/Worker/QueueWorkerService.cs:305`, `src/Naravel.Queue.Database/DatabaseQueueDriver.cs:45`, `src/Naravel.Queue.File/FileQueueDriver.cs:132`, `src/Naravel.Queue.Redis/RedisQueueDriver.cs:74`, `src/Naravel.Queue.Kafka/KafkaQueueDriver.cs:93`, `src/Naravel.Queue.RabbitMQ/RabbitMqQueueDriver.cs:114`, `tests/Naravel.Queue.Providers.Tests/QueueProviderContractTests.cs:40`, `tests/Naravel.Queue.Tests/DriverTests.cs:168`.
b. **IMPLEMENTED (D-13, R07.T03).** `QueueWorkerService.StartAsync` throws before starting when a driver's visibility timeout is below the worker `JobTimeout`, and logs a warning when `MaxJobTimeout` is set and the driver's visibility is below `MaxJobTimeout + VisibilityMargin`. Evidence: `src/Naravel.Queue/Worker/QueueWorkerService.cs:87`, `src/Naravel.Queue/Worker/QueueWorkerService.cs:343`, `tests/Naravel.Queue.Tests/WorkerStartupValidationTests.cs`.
c. **IMPLEMENTED.** Trace fields are nullable/additive, and the worker restores trace context. `Old_chain_envelope_without_connection_continues_on_the_worker_connection` processes an envelope serialized without nullable fields, including the trace fields; it does not explicitly assert their absence. Evidence: `src/Naravel.Queue/Drivers/QueuedMessage.cs:49`, `src/Naravel.Queue/Drivers/QueuedMessage.cs:52`, `src/Naravel.Queue/Worker/QueueWorkerService.cs:157`, `tests/Naravel.Queue.Tests/WorkerTests.cs:229`.
d. **IMPLEMENTED for SQLite Development/Test; production provider DDL remains consumer-managed.** `src/Naravel.Queue.Database/Schema/sqlite.sql` is embedded and shipped as a plain file; `QueueSchema.SqliteScript` exposes it and `EnsureSqliteSchemaAsync` applies it only in Development/Test/Testing. `docs/en/queue.md` documents EF Core migrations as the production path for all providers and documents the UTC-ticks converter needed by the SQLite script. No SQL Server, PostgreSQL or MySQL scripts are shipped, and the owner decided on 2026-11-22 (AD-016, option A) that they are not part of the accepted deliverable: "SQL scripts" in the approval above means the SQLite script and the opt-in development/test helper, and production schema for every provider stays with the application's own EF Core migrations. Evidence: `src/Naravel.Queue.Database/QueueSchema.cs`, `src/Naravel.Queue.Database/Schema/sqlite.sql`, `tests/Naravel.Queue.Providers.Tests/DatabaseSchemaTests.cs`.
e. **IMPLEMENTED (D-21, R17).** Kafka `PopAsync` calls `IConsumer.Consume(TimeSpan.Zero)` and awaits a short cancellable delay between polls; an idle poll does not block a worker thread. The roadmap audit records D-21 closed, and `docs/en/queue.md` documents the non-blocking 20 ms polling interval and cancellation behavior. Evidence: `src/Naravel.Queue.Kafka/KafkaQueueDriver.cs`, `tests/Naravel.Queue.Providers.Tests/QueueProviderContractTests.cs`, `roadmap/AUDIT.md` D-21.
f. **Historical package fix; provider client replaced for 0.4.0.** The 0.3.0 train pinned `MessagePack` 3.1.12 with `EnyimMemcachedCore` 3.5.2 to address D-65. Naravel does not expose MessagePack as its own serialization API; the Memcached provider uses its client's transcoder. R36.1 replaces that client with `VIEApps.Enyim.Caching` 10.10.2609.2, whose transcoder uses `MsgPack.Cli`; the direct `MessagePack` pin is no longer needed. `MemcachedSerializerRoundTripTests` continues to exercise the provider transcoder against a real Memcached service for common CLR types and objects. This is indirect client integration coverage, not a direct serializer-library API test. Evidence: `Directory.Packages.props`, `roadmap/AUDIT.md` D-65, `tests/Naravel.Cache.Tests/CacheStoreContractTests.cs` (Memcached serializer round-trip tests), and the R36.1 dependency decision in PDR-027.


## Architecture review veto — 2026-11-08 (post-Revert revalidation)

The 2026-10-06 approval remains historical and does not waive **AV-009**: `BatchAsync` must not leave a permanently-pending batch when only a prefix of its planned messages was published. The current implementation registers the full job count before sequential publishing and has no partial-publication recovery contract. The required design must expose/reconcile partial publication and account for each planned member without assuming an atomic transaction across arbitrary brokers. See [the architecture veto register](../../audits/package-architecture/ARCHITECTURE-VETOES.md) and owner decision AD-009.

The following behavior clarifications are still open and are not silently decided by this review:
- AD-010: failed-job retry for a member of a terminal batch (independent retry vs reopening original batch accounting).
- AD-011: empty batch behavior.

These are recorded in [OWNER-DECISIONS.md](../../audits/package-architecture/OWNER-DECISIONS.md). No implementation or public API change is authorized by this audit entry.

## Owner-approved amendment — AD-009 A1 (2026-12-02)

Persist batch/member `Dispatching` state before dispatch, use deterministic member IDs, and mark the batch dispatched after publication. If partial failure occurs, throw `PartialBatchDispatchException` with the batch identity and member dispatch states. Add an idempotent reconciler and `ReconcileAsync(batchId)` so every member is published or terminally accounted for. Do not claim atomic publication across arbitrary drivers. The final API and 0.4.0 compatibility change are approved in PDR-027; no additional PDR gate remains. Never include payloads or secrets in diagnostics.

## Owner-approved amendment — AD-012 (2026-12-02)

Register a shared `TimeProvider` through `AddQueue`, respecting a host-provided instance and defaulting to `TimeProvider.System`. Inject it into Queue runtime and provider operations for UTC timestamps, deadlines and delays. Use `GetUtcNow()` for wall-clock timestamps and monotonic timestamps for elapsed time; keep public constructors compatible and add only separately approved overloads where direct construction needs a deterministic test seam. Use controllable-clock tests for retry timing, worker maximum runtime, Kafka polling and provider delay boundaries. This is assigned to R36.1; no runtime behavior changes in this PDR amendment.

## Owner-approved amendment — FILE-005 (2026-12-02)

Before quarantine is added, producer writes must use a same-volume temporary file followed by `File.Move`. Then move corrupt/null pending or reserved files into `{queue}/quarantine/` with collision-safe names. A partially written file must not be quarantined, and one corrupt reserved file must not stop reclaim. Add safe warnings, a counter metric, configurable size cap/retention, no rescanning, and operator list/requeue/purge APIs. Never expose payloads or secrets. Assigned to R36.4.

## Owner-approved amendment — RQM-002 (2026-12-02)

Add `GetSizesAsync` returning Ready, Delayed and nullable Reserved counts where a driver cannot report reservations.
`SizeAsync` means Ready + Delayed for every driver and excludes reserved work. Memory and File classify their local
pending messages; Database classifies its persisted availability timestamps; Redis counts due delayed scores as Ready
and future scores as Delayed; RabbitMQ reports ready and delay queue message counts as an approximate, non-atomic
snapshot; Kafka retains its documented unavailable sentinel (`Ready = -1`,
`Delayed = 0`, `Reserved = null`) and directs operators to approximate consumer-group lag tooling. Add shared contract
and RabbitMQ-backed tests. This API and behavior change are assigned to R36.4 and approved in PDR-027.


## Architecture review veto — Naravel.Queue.Memory (2026-11-08)

**AV-010** records a target-architecture requirement for the in-process Memory driver: its static queue lists, per-queue lock objects and private failed-message dictionary must have a bounded lifecycle while preserving the documented sharing between driver instances with the same connection name. Empty-queue probes must not leak unbounded state, and terminal failures must not retain unreachable payloads forever. See [the architecture veto register](../../audits/package-architecture/ARCHITECTURE-VETOES.md) and [report 07](../../audits/package-architecture/reports/07-Naravel.Queue.Memory.md).

The Memory driver's cancellation-token parameters must also be honored consistently; cancelled calls must not enqueue, reserve, acknowledge, release, fail or mutate queue state. The File provider's static per-queue `QueueGates` semaphore table is also covered by AV-010: it must have a safe bounded lifecycle while preserving coordination among active callers on the same filesystem queue.


## Architecture review veto — File queue path containment (2026-11-08)

**AV-011** records a release-blocking path-boundary requirement for `Naravel.Queue.File`: queue names must map safely and injectively below the configured base path. The current delete-invalid-characters sanitization allows `..` path traversal and aliases distinct logical names into the same folder. The owner must approve the backward-compatible safe-name validation or a versioned encoded layout/migration policy under [AD-014](../../audits/package-architecture/OWNER-DECISIONS.md) before implementation.

See [report 08](../../audits/package-architecture/reports/08-Naravel.Queue.File.md). No runtime code or on-disk data was changed by the audit.

**Disposition (2026-11-15):** [AD-014](../../audits/package-architecture/OWNER-DECISIONS.md) was decided as option A, and PR #293 fixed the path containment: a queue name is used unchanged or rejected, and the folder of every accepted name is unchanged. The residual case of letter case and reserved device names is FILE-007 in the same report: PR #308 rejected the reserved device names on 2026-11-19, and the owner accepted the letter-case limit (D-96).


## Architecture review veto — Database queue contracts (2026-11-08)

- **AV-012 — Positive reservation visibility:** Database, File and Redis drivers accept non-positive visibility timeouts; these values make an active reservation immediately eligible for reclaim. Reclaim-capable drivers must reject zero/negative timeouts at constructor and configuration boundaries. See [the veto register](../../audits/package-architecture/ARCHITECTURE-VETOES.md), findings DBQ-001 / FILE-004 and owner decision AD-017. AV-012 was fixed on 2026-11-20: the File driver by PR #311, and the Database and Redis drivers by PR #313.
- **DBQ-002 — SizeAsync semantics:** resolved in R36.4/RQM-002 on the working branch. `GetSizesAsync` reports Database reserved rows separately, and `SizeAsync` now counts only ready plus delayed work; service-backed CI evidence remains pending.
- **DBQ-003 — Transactional enqueue connection:** the current `DatabaseJobEnqueuer` uses the normal message factory, which persists the QueueManager default or caller-selected Connection. PDR-023 says Connection is ignored for transactional enqueue; the actual behavior can route chain follow-ups and failed-job retries to another backend. The owner must decide the enqueuer's explicit Database connection identity under AD-015 before changing the API.
- **SQLite quickstart:** the package README's SQLite example must show the UTC-ticks converter required by the shipped SQLite schema; see DBQ-004.
- **Schema deliverable record:** a SQLite DDL script and opt-in Development/Test helper now exist. PDR implementation item d has been corrected to reflect that current state; whether provider-specific DDL scripts are also required remains AD-016.

No runtime code or tests were changed by this architecture review.


## Redis Queue architecture review follow-up — 2026-11-08

- **AV-009 / RQR-004:** the Redis batch repository writes the batch hash and callback-recovery index in two separate commands. Failure after the hash write leaves a batch that startup recovery cannot enumerate.
- **AV-012 / RQR-001:** RedisQueueDriver does not reject a zero/negative visibility timeout; this makes a live reservation immediately eligible for reclaim. Fixed on 2026-11-20 by PR #313.
- **RQR-002:** RedisQueueDriver.SizeAsync does not inspect its cancellation token before its eleven Redis count operations.
- **AD-018:** FailScript writes a per-queue failed list that has no public read/cleanup path, in addition to the optional RedisFailedJobStore. Confirm whether this is an intended administrative DLQ.
- **AD-019:** RedisBatchRepository's batch index has no retention/removal lifecycle and is scanned in full on worker startup.
- **AD-020:** StackExchange.Redis commands do not take a CancellationToken; cancellation semantics after issuing a command need an explicit contract.

See [report 10](../../audits/package-architecture/reports/10-Naravel.Queue.Redis.md) and [OWNER-DECISIONS.md](../../audits/package-architecture/OWNER-DECISIONS.md). No Redis key layout, runtime code or tests were changed by this review.
