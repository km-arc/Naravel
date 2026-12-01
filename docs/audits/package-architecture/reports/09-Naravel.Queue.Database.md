# Review Report — Naravel.Queue.Database

## Review metadata

- Package ID: `Naravel.Queue.Database` (SDK default from project/assembly name; no explicit `PackageId`).
- Source project: `src/Naravel.Queue.Database/Naravel.Queue.Database.csproj`.
- Source-review baseline: `main` at `c2b7e88b552088b7606286173fa6e51156163f1d`; latest repository baseline: `main` at `852db2c3c1be593a32fdce5318c18d0cd31149be` (PR #247; only unrelated NuGet pages changed).
- Review date: 2026-11-08.
- Reviewer mode: principal-architect source, contract and provider-test review; independent fresh-session review NOT RUN.
- Status: REVIEWED WITH FINDINGS (source inspection only; runtime verification pending).
- Files inspected: package project metadata and references; shipped/unshipped API; queue, failed-job and batch record entities; DatabaseQueueDriver; transactional DatabaseJobEnqueuer; failed-job and batch repositories; model/schema extensions; SQLite DDL/resource; DI registration/default configuration; shared queue contract; SQLite provider contract and schema tests; transactional enqueue tests; Queue guide, package README, PDR-012 and PDR-023.
- Dependency map: references `Naravel.Queue` and EF Core abstractions/relational packages; no concrete database provider is referenced. The consuming application supplies SQL Server, PostgreSQL, SQLite or MySQL provider packages. Package remains optional.
- Verification performed: reservation/reclaim/ack/release/fail control-flow review; CAS/fencing path; SizeAsync semantics compared with IQueueDriver contract and other providers; transactional enqueue message creation and downstream chain/retry routing; SQLite value-conversion requirement; schema helper and DDL/test alignment.
- Verification NOT RUN: `dotnet restore`, `dotnet build`, `dotnet test`, SQL Server/Postgres/MySQL service integration, SQLite boundary reproductions, high-concurrency claim tests, mutation testing and independent review.

## Executive assessment

- The core Database driver is provider-agnostic and uses an atomic conditional update to claim rows. Stale reservations increment Attempts; a reservation token fences late acknowledgements/releases/failures; cancellation tokens are passed into EF operations.
- The opt-in SQLite schema helper is safely restricted to Development/Test/Testing. Production schema creation is delegated to consumer-managed EF migrations; no automatic DDL runs at startup.
- Three correctness/contract gaps remain: non-positive visibility timeouts can reclaim live reservations immediately; SizeAsync counts rows currently reserved by workers despite the documented pending-only contract; and DatabaseJobEnqueuer persists a Connection value that PDR-023 says must be ignored, which can route chained jobs and failed-job retries to a different backend.
- The package-specific README presents SQLite in its quickstart but omits the UTC-ticks value converter required by the shipped SQLite DDL and polling query. The full English Queue guide includes the converter, but the package README quickstart does not.
- The PDR-012 implementation record still says no SQL scripts are checked in, although a SQLite script is now embedded and shipped beside the source. It also leaves open whether a SQLite-only development/test schema helper satisfies the approved “SQL scripts” deliverable.
- No runtime code, tests, dependencies or public APIs were changed by this review.

## Findings

### [P2] DBQ-001 — Non-positive visibility timeout can cause immediate concurrent redelivery

- Remediation state: VERIFIED CLOSED — fixed on 2026-11-20 by PR #313 (merge `b491ccc`); CI [run 44731949132](https://github.com/km-arc/Naravel/actions/runs/44731949132) on the PR branch (head `1c1c461`) is green on Windows, macOS and Ubuntu, and CI [run 44733452713](https://github.com/km-arc/Naravel/actions/runs/44733452713) on `main` at the merge (`b491ccc`) is green too.
- Resolution: the `DatabaseQueueDriver<TContext>` constructor throws `ArgumentOutOfRangeException` (`ParamName` `visibilityTimeout`) for a timeout of zero or less and keeps the five-minute default. The `AddDatabaseDriver` registration throws `InvalidOperationException`, naming the store and `VisibilityTimeoutSeconds` and quoting the value, for zero, a negative number or NaN; because the Manager runs the factory lazily, this happens when the store is first resolved and not when `AddDatabaseDriver` runs. A value that is not a number still throws `FormatException`. `DatabaseVisibilityTimeoutTests` (in `Naravel.Queue.Providers.Tests`, no database server needed) covers zero and negative values, the smallest positive value, the default and the registration for several values. `PublicAPI` files are unchanged; `docs/en/queue.md`, `docs/nuget/Naravel.Queue.Database.md` and the `Fixed` entry of `CHANGELOG.md` record the behaviour change of a released 0.x package. Owner decision AD-017 was confirmed on 2026-11-20. NOT RUN: a two-worker test of a live reservation, the independent review and the mutation testing. The evidence below describes the baseline.
- Architecture disposition: VETO AV-012 — every reclaim-capable driver must reject non-positive visibility timeouts.
- Evidence status: CONFIRMED BY SOURCE-LEVEL CONTROL-FLOW ANALYSIS; duplicate-delivery reproduction NOT RUN.
- Evidence: `src/Naravel.Queue.Database/DatabaseQueueDriver.cs:24-27` assigns the supplied visibility timeout (or a five-minute default) without validating that it is positive. In `PopAsync` at lines 42-50, `staleBefore` is calculated as `now - _visibilityTimeout` and every reserved row with `ReservedAt < staleBefore` is reset to unreserved and has Attempts incremented. DI configuration at `src/Naravel.Queue.Database/ServiceCollectionExtensions.cs:64-65` parses `VisibilityTimeoutSeconds` and passes `TimeSpan.FromSeconds` directly to the constructor without a range check.
- Affected contract: the Database driver's visibility/reclaim guarantee for constructor and configured `VisibilityTimeoutSeconds` values less than or equal to zero.
- User impact: with a zero or negative value, a later PopAsync can clear a reservation while the original worker is still executing. Another worker can then reserve and run the same message concurrently. The ReservationId protects stale settlement after a reclaim; it cannot prevent the duplicate execution that the invalid timeout itself triggers.
- Trigger / failure scenario: configure `VisibilityTimeoutSeconds = "0"`, let worker A reserve a row, then worker B calls PopAsync moments later. Since `staleBefore` is now, worker A's earlier ReservedAt is already less than that value; worker B clears the reservation and receives the same job before A has completed.
- Why existing tests do not catch it: provider tests use positive 100 ms/600 ms timeouts and the default five-minute timeout. There is no constructor or DI test for zero/negative values and no two-worker test proving the invalid setting is rejected before a reservation can be reclaimed.
- Required correction: reject zero, negative, NaN and non-finite visibility values before a driver is registered. Validate both the public constructor and the configuration boundary, with an error identifying the store and `VisibilityTimeoutSeconds`. Keep the positive default.
- Regression tests required: constructor rejects TimeSpan.Zero and negative values; configuration rejects zero/negative/non-finite values; a positive small timeout still reclaims after its expected boundary; two workers cannot concurrently receive a live reservation.
- Public API / PDR / release impact: fail-fast configuration validation; no public API change is needed.

### [P2] DBQ-002 — SizeAsync counts reserved/in-flight jobs as pending

- Remediation state: OPEN.
- Evidence status: CONFIRMED BY SOURCE AND INTERFACE CONTRACT; reserved-row reproduction NOT RUN.
- Evidence: `src/Naravel.Queue.Database/DatabaseQueueDriver.cs:133-136` counts rows where `Queue == queue && FailedAt == null` but does not filter `ReservedAt == null`. `src/Naravel.Queue/Drivers/IQueueDriver.cs` documents SizeAsync as the approximate number of pending (ready + delayed) messages. The File driver counts files in the pending directory only; Memory removes a message from its available queue when it is popped. The shared provider contract checks size before Pop and after Ack, but not while a message is reserved.
- Affected contract: `IQueueDriver.SizeAsync` for the Database provider while one or more jobs are being processed.
- User impact: dashboards, autoscalers and queue-depth alerts observe a reserved job as still pending. The count can therefore overstate work available for another worker and disagree with other providers. During long-running jobs, a queue with no waiting messages may report a non-zero backlog indefinitely.
- Trigger / failure scenario: push one message, call PopAsync and keep its reservation live, then call SizeAsync. The current query returns 1 even though the message is reserved and cannot be popped by another worker.
- Why existing tests do not catch it: `QueueDriverContractTests` asserts size 1 after push and 0 after ack/fail; no test asserts the value between PopAsync and AckAsync.
- Required correction: make the Database definition match the interface's pending semantics by excluding currently reserved rows, or explicitly change the shared contract and all providers if the owner intends SizeAsync to include in-flight work. The recommendation is to preserve the existing documented ready+delayed meaning.
- Regression tests required: push then pop a single message and assert SizeAsync is zero while the reservation is live; add a delayed message and assert it remains counted until reserved; after stale reservation reclaim it should become pending again; keep failed rows excluded.
- Public API / PDR / release impact: behavioral correction to an existing provider implementation; no public API change expected.

### [P2] DBQ-003 — Transactional enqueue preserves Connection even though PDR-023 requires it to be ignored

- Remediation state: DECIDED, NOT IMPLEMENTED — the owner deferred AD-015 remediation until after 0.3.0; it does not block the tag. Connection binding remains unimplemented and is stated in the Unreleased release note.
- Evidence status: CONFIRMED BY SOURCE-LEVEL CONTROL-FLOW ANALYSIS; end-to-end chain/retry reproduction NOT RUN.
- Evidence: `DatabaseJobEnqueuer.Enqueue` calls `_factory.CreateMessage(job, configure)` and stores the resulting envelope unchanged through `JobRecordMapper.ToRecord`. The factory is the normal `JobDispatcher.CreateMessage` path: `BuildOptions` copies `Job.Connection` and applies the caller's configure action; `BuildMessage` then sets `Connection = options.Connection ?? _manager.DefaultConnectionName`. This value is persisted in `JobRecord.Connection`. PDR-023 `Contract` explicitly says `options.Connection` is ignored because the job is stored in this database and must be consumed by a worker on the database connection. Downstream, `QueueWorkerService.ApplyChainOptions` uses `message.Connection` for chain follow-ups, and `FailedJobManager.RequeueAsync` republishes through `_queues.Connection(message.Connection)`.
- Affected contract: `DatabaseJobEnqueuer.Enqueue(DbContext, IJob, configure)` for an application whose default queue connection is not the Database store, or whose job/configure callback selects another connection.
- User impact: the initial job is written to the caller's database transaction as intended, but the persisted envelope can claim a Redis/Memory/other connection. If it later creates chained jobs, those follow-ups can be dispatched to the other backend. If it reaches permanent failure, FailedJobManager retry can republish it through that different connection instead of the database queue. This breaks the transactional enqueue routing guarantee and can split one logical job flow across stores unintentionally.
- Trigger / failure scenario: the application's queue default is `redis` and the Database driver is registered as a separate store `db`. Calling `DatabaseJobEnqueuer.Enqueue(db, new MyJob())` uses the ordinary message factory, which records Connection `redis`. The row itself is committed in the database and consumed by the `db` worker, but any chain created from its envelope uses `redis`; failed-job retry likewise resolves `redis`. An explicit `configure: o => o.OnConnection("redis")` has the same issue.
- Why existing tests do not catch it: `TransactionalEnqueueTests` uses a `StubFactory` whose hard-coded Connection is already `database`. It does not use the real registered `JobDispatcher`/`IJobMessageFactory` with a non-Database default or explicit connection. It verifies transaction atomicity, not downstream routing.
- Owner decision/status: AD-015 selected the direction of binding the enqueuer to one named Database queue connection, persisting that name and rejecting a mismatch. Remediation is deferred post-0.3.0; the registration API shape remains to be approved before implementation. The enqueuer still does not bind to the owning Database connection.
- Architect recommendation: bind the enqueuer to an explicit named Database queue connection (or a narrowly scoped factory whose owner is known) and force the stored envelope to that connection; reject an incompatible selected store instead of silently persisting an external route. Do not let a caller's unrelated OnConnection option override the database transaction boundary.
- Regression tests required: use the real message factory with a Redis default and a separately named Database store; enqueue a plain job, a Job with Connection set, and a configure action with OnConnection; verify the stored envelope retains the owning Database connection; run a chain follow-up and a failed-job retry and assert both stay on that connection.
- Public API / PDR / release impact: likely additive API/DI configuration or factory registration change. Owner decision AD-015 is required before selecting the contract.

### [DOC] DBQ-004 — SQLite package quickstart omits the required UTC-ticks value converter

- Remediation state: OPEN — DOCUMENTATION.
- Evidence status: CONFIRMED.
- Evidence: the package README `docs/nuget/Naravel.Queue.Database.md` demonstrates `UseSqlite` and `modelBuilder.ConfigureQueueJobs()` but does not add any DateTimeOffset converter. The shipped SQLite DDL `src/Naravel.Queue.Database/Schema/sqlite.sql` stores `CreatedAt`, `AvailableAt`, `ReservedAt` and `FailedAt` for `JobRecord` as INTEGER ticks. The full guide `docs/en/queue.md` explicitly states that SQLite cannot compare/order DateTimeOffset values stored as text for the polling query and instructs consumers to add a `ValueConverter<DateTimeOffset, long>` for all four JobRecord properties. The test context in `tests/Naravel.Queue.Providers.Tests/QueueProviderContractTests.cs` also applies the converter manually.
- Affected contract: the Database package quickstart when a consumer follows the shown SQLite example and uses the shipped SQLite script or an equivalent migration without the required converter.
- User impact: the package README's apparently complete SQLite setup omits a required model mapping. Consumers can create the schema and register the driver successfully yet encounter provider translation/comparison failures or incorrect ordering when the worker queries DateTimeOffset columns. The full Queue guide has the missing instruction, but the package README's own quickstart does not surface it.
- Recommended correction: add the SQLite-only UTC-ticks converter in the README's SQLite example and clarify that it is not needed for providers with native DateTimeOffset support. Keep the package README and full Queue guide synchronized.
- Regression / verification required: compile/run the package README's SQLite snippet against a real SQLite schema; assert the model uses integer UTC ticks and that ready/delayed/reclaimed timestamp predicates and ordering work.
- Public API / PDR / release impact: documentation-only.

### [OBS — OWNER SCOPE DECISION] DBQ-005 — PDR-012's SQL-script implementation record is stale and the deliverable scope is ambiguous

- Remediation state: OPEN — OWNER DECISION / PDR RECORD UPDATE.
- Evidence status: CONFIRMED SOURCE AND PDR TEXT.
- Evidence: `PDR-012` owner implementation record item d still says no checked-in SQL scripts or provider migration files were found. Current source contains `src/Naravel.Queue.Database/Schema/sqlite.sql`, embeds it as `Naravel.Queue.Database.Schema.sqlite.sql`, and exposes it through `QueueSchema.SqliteScript` plus an opt-in Development/Test/Testing-only helper. It covers QueueJobs, QueueFailedJobs and QueueBatches. The docs state that production schema changes use consumer-managed EF Core migrations for every provider; no checked-in SQL Server, PostgreSQL or MySQL scripts are present.
- Affected contract: PDR-012's approved schema deliverables and the accuracy of its implementation record.
- User impact: the PDR currently records a completed SQLite schema helper as absent, while the broad wording “Ship SQL scripts for the queue tables” does not state whether SQLite-only is the accepted development/test deliverable or whether the owner expected vendor-specific scripts for all supported providers.
- Owner decision required: confirm whether the SQLite DDL + opt-in development/test helper satisfies the approved scope, with EF migrations as the production path for other providers, or whether provider-specific SQL scripts are still expected. The recommendation is to accept the current SQLite-only helper plus consumer-managed EF migrations, then correct item d in the PDR; avoid maintaining duplicate vendor DDL where EF migrations already provide the supported production schema path.
- Regression / verification required: once scope is agreed, keep the PDR implementation record accurate; existing DatabaseSchemaTests verify the SQLite helper is opt-in/idempotent and its columns match the model. No provider-specific schema script should be claimed unless it exists and has corresponding integration verification.
- Public API / PDR / release impact: PDR scope clarification; owner decision AD-016 required.

## Existing guarantees and verified coverage

- Queue rows are claimed using a compare-and-swap update after selecting at most 20 ready candidates, and the reservation token fences stale Ack/Release/Fail operations.
- Stale reservation reclaim clears the reservation token and increments Attempts; release writes the worker's Attempts and Error values back to the row.
- Cancellation tokens are passed to EF async query, update, save and delete calls.
- The package supplies entities/model mappings for QueueJobs, QueueFailedJobs and QueueBatches and a SQLite-specific idempotent DDL script/helper restricted to Development/Test/Testing.
- Production schema changes are application-managed EF Core migrations; the helper never runs automatically on startup or service registration.
- PDR-023's DatabaseJobEnqueuer is an outbox-by-construction for the Database queue: job rows are tracked by the caller's DbContext and commit/rollback with business rows. Tests cover commit, rollback, delayed availability, queue options, uniqueness rejection, null arguments and unmapped context.
- Shared provider contract tests cover push/pop/ack/release/fail/priority/delay/concurrency; SQLite tests cover stale reservation attempt increments and stale-owner fencing. Schema tests compare DDL/model column names and run the helper twice in Development/Test/Testing while refusing Production/Staging.
- Gaps: no zero/negative timeout tests; no SizeAsync assertion while reserved; transactional enqueue tests replace the production message factory with a stub that hardcodes Connection; package README SQLite example does not compile the UTC-ticks mapping; the PDR schema record is stale/underspecified.

## Test assessment

- Reviewed: Database schema tests; SQLite queue provider contract; transactional enqueue tests; shared QueueDriverContractTests; DatabaseQueueDriver, DatabaseFailedJobStore, DatabaseBatchRepository and DatabaseJobEnqueuer source; package metadata/API baseline; SQLite DDL; Queue guide and NuGet README; PDR-012 and PDR-023.
- Tests run for this review: NONE.
- Build/CI: NOT RUN by this audit session.
- SQL Server/Postgres/MySQL service tests: NOT RUN by this audit session.
- Mutation testing: NOT RUN.
- Independent review: NOT RUN.

## Risk summary and next action

- P1: none established in this package review.
- P2: DBQ-001 (non-positive visibility timeout, VERIFIED CLOSED by PR #313); DBQ-002 (SizeAsync includes reserved rows); DBQ-003 (transactional enqueue misroutes chains/retries through a preserved Connection).
- DOC: DBQ-004 (SQLite README omits UTC-ticks converter).
- OBS / owner decision: DBQ-005 (PDR schema deliverable scope and implementation record).
- Recommended next task: obtain AD-015 and AD-016 before changing the enqueuer API or PDR scope (AD-017 is decided and DBQ-001 is fixed); add regressions for reserved SizeAsync and real-factory transactional routing; correct the SQLite README converter example. Do not change runtime code or add provider-specific DDL during this audit pass.

## Plain-language explanation

### DBQ-001 — A zero or negative visibility timeout can make a live reservation look expired

- **In everyday words:** The Database driver accepts a reservation timeout of zero or less. The next worker can then treat a job as abandoned immediately, even though the first worker is still processing it.
- **A realistic example:** Worker A reserves a row with `VisibilityTimeoutSeconds = 0`. Worker B polls moments later and clears A's reservation, then takes the same job.
- **What we checked:** `src/Naravel.Queue.Database/DatabaseQueueDriver.cs`, constructor around lines 24–27 and `PopAsync` around lines 42–50; DI parsing is in `ServiceCollectionExtensions.cs` around lines 64–65.
- **Why that proves the risk:** The timeout is used directly to calculate the stale-reservation cutoff, so a non-positive value can make a new reservation satisfy the expiry test.
- **What is proven, and what is not:** Since the change of PR #313, a test run in CI shows that the constructor and the configuration refuse zero and negative values and that the smallest positive value and the default still work. Still not proven here: no two-worker duplicate-delivery run was done, before or after the change.
- **Safe outcome and proof:** A zero or negative timeout is refused in both the public constructor and the DI configuration, and a positive one behaves as before.

### DBQ-002 — SizeAsync counts jobs that are already reserved by a worker

- **In everyday words:** The size query counts every non-failed job, including jobs that a worker has already taken. It therefore reports more pending work than another worker can actually receive.
- **A realistic example:** There is one job. A worker takes it and keeps the reservation. `SizeAsync` still reports one pending job even though no job is ready for another worker.
- **What we checked:** `src/Naravel.Queue.Database/DatabaseQueueDriver.cs`, around lines 133–136, filters failed rows but not reserved rows. The `IQueueDriver.SizeAsync` contract describes ready plus delayed work.
- **Why that proves the mismatch:** The database query includes reserved rows while other reviewed providers and the interface's documented meaning count work available or waiting, not work already being processed.
- **What is not yet proven here:** No live reserved-row size test was run.
- **Safe outcome and proof:** Match the documented pending meaning by excluding live reservations. Test size before pop, while a reservation is held, with a delayed job, after acknowledgement and after stale-reservation recovery.

### DBQ-003 — A job saved inside a database transaction can later send follow-up jobs to a different queue backend

- **In everyday words:** The job is written into one database, but its saved message can still name a different queue connection. Later chain jobs or retries may follow that other connection.
- **A realistic example:** The application's default queue is Redis, but a job is inserted in the Database queue inside a database transaction. The first job is consumed from the database, while a chained job or failed-job retry may be sent to Redis.
- **What we checked:** `DatabaseJobEnqueuer.Enqueue` and the normal message factory path, `JobDispatcher.BuildOptions/BuildMessage`, plus `JobRecordMapper.ToRecord`. The report compares this with PDR-023, which says the connection option should be ignored for transactional enqueue.
- **Why that proves the risk:** The message factory keeps `Connection` from the job or default options and persists it, even though the database transaction owns the initial row.
- **What is not yet proven here:** This routing path was traced in source; a real end-to-end chain/retry reproduction was not run.
- **Safe outcome and proof:** The stored message must keep the identity of the Database connection that owns the transaction. Test a Redis default plus a separately named Database store, and verify plain jobs, explicit `OnConnection`, chain follow-ups and failed-job retries all stay on the owning database. Decision AD-015 is required before choosing the connection-binding API.

### DBQ-004 — The SQLite package quickstart omits a required date/time conversion

- **In everyday words:** The package README looks like a complete SQLite setup, but it leaves out a mapping needed for the queue's date/time columns.
- **A realistic example:** A developer follows only the package README, creates the SQLite schema and registers the driver. The worker's query for ready or delayed jobs may then fail or order the date values incorrectly.
- **What we checked:** `docs/nuget/Naravel.Queue.Database.md` shows the SQLite setup without the converter. The shipped `sqlite.sql` stores four `DateTimeOffset` values as integer ticks, while `docs/en/queue.md` and the provider test context show the required UTC-ticks converter.
- **Why that proves the mismatch:** The README's setup omits a mapping that the full guide and tests require for the schema being shown.
- **What is not yet proven here:** This is a documentation omission; the README snippet was not compiled against a real SQLite schema during this audit.
- **Safe outcome and proof:** Add the SQLite-only converter to the package example and keep it in sync with the main guide. Compile and run the exact README example and verify ready/delayed ordering and time comparisons.

### DBQ-005 — The implementation record in PDR-012 no longer matches the checked-in SQLite schema helper

- **In everyday words:** The architecture decision document says no SQL script exists, but the repository now contains a SQLite script and a helper that exposes it. The document also does not clearly say whether SQLite-only scripts are enough.
- **A realistic example:** A maintainer reads PDR-012 and concludes no schema script was delivered, even though the SQLite development/test helper is present. Another maintainer may assume scripts exist for SQL Server, PostgreSQL and MySQL, when they do not.
- **What we checked:** `PDR-012`, its owner implementation record, `src/Naravel.Queue.Database/Schema/sqlite.sql`, `QueueSchema.SqliteScript` and the opt-in helper. The report also checks the docs describing consumer-managed EF migrations for production.
- **Why that proves the mismatch:** The written decision record is stale relative to the checked-in source, and the scope of the promised scripts is not explicit.
- **What is not yet proven here:** The source and PDR text were inspected; this is not a runtime defect and no provider-specific script was inferred where none exists.
- **Safe outcome and proof:** The owner must confirm whether SQLite DDL for development/tests plus consumer-managed production migrations is the intended deliverable. Then update PDR-012 to match. Do not claim SQL scripts for providers unless they exist and have been verified. Decision AD-016 remains open.
