# Naravel.Queue

A Laravel-inspired, driver-based background job queue for .NET, built on `Naravel.Foundation`
(`Manager<IQueueDriver, QueueOptions>`). Laravel equivalent: `illuminate/queue`
(`Queue::push()`, `Queue::connection()`, `php artisan queue:work`).

## Quickstart

The shortest working setup: one job, one in-process worker, no broker. The memory driver needs no package beyond `Naravel.Queue.Memory`, so you can try everything on this page before choosing a real driver.

```sh
dotnet add package Naravel.Queue.Memory
```

```json
{
  "NaravelQueue": {
    "Default": "local",
    "Stores": { "local": { "Driver": "memory" } }
  }
}
```

```csharp
using Naravel.Queue.Dispatch;
using Naravel.Queue.Extensions;
using Naravel.Queue.Jobs;
using Naravel.Queue.Memory;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddQueue(builder.Configuration).AddMemoryDriver(builder.Configuration);
builder.Services.AddQueueWorker();                          // the worker: a hosted service that runs the jobs

var app = builder.Build();

app.MapPost("/welcome", async (string email, IJobDispatcher jobs, CancellationToken ct) =>
{
    var id = await jobs.DispatchAsync(new SendWelcomeEmailJob(email), cancellationToken: ct);
    return Results.Accepted(value: new { id });             // answers at once; the job runs on the worker
});

app.Run();

public sealed class SendWelcomeEmailJob : Job
{
    public string ToEmail { get; set; } = default!;

    public SendWelcomeEmailJob() { }                        // the worker rebuilds the job from JSON, so it needs this constructor
    public SendWelcomeEmailJob(string toEmail) => ToEmail = toEmail;

    public override Task HandleAsync(JobContext context, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Sending to {ToEmail} (attempt {context.Attempt} of {context.MaxAttempts})");
        return Task.CompletedTask;
    }
}
```

`POST /welcome?email=ada@example.com` answers `202 Accepted` with the message id, and the console shows the line from the job a moment later. The worker takes jobs from the `default` queue, one at a time.

The second argument of `DispatchAsync` is the dispatch options (`o => o.DelayFor(...)`), so pass the token by name: `cancellationToken: ct`.

Memory jobs live in the process: they are gone when it stops, and a second process cannot see them. For jobs that must survive a restart or run on another machine, choose a driver from the table below; the application code stays the same.

## Packages

| Package | Driver | Extension method |
|---|---|---|
| `Naravel.Queue.Memory` | `memory` (in-process, zero deps) | `AddMemoryDriver(configuration)` |
| `Naravel.Queue.File` | `file` (JSON files on disk) | `AddFileDriver(configuration)` |
| `Naravel.Queue.Redis` | `redis` | `AddRedisDriver(configuration)` |
| `Naravel.Queue.Database` | `database` (any EF Core provider) | `AddDatabaseDriver<TContext>(configuration)` |
| `Naravel.Queue.RabbitMQ` | `rabbitmq` | `AddRabbitMqDriver(configuration)` |
| `Naravel.Queue.Kafka` | `kafka` | `AddKafkaDriver(configuration)` |

> **Kafka does not support delayed delivery** (`DelayFor`, `RunAt`, retry `Backoff`). See
> [Kafka: no delayed delivery](#kafka-no-delayed-delivery) before choosing it for jobs that wait.

## Configuration

Every Naravel module uses one shared keyword, `"Stores"`, for its named connections (PDR-005) - the
C# API still says "connection", matching Laravel:

```json
{
  "NaravelQueue": {
    "Default": "redis",
    "Stores": {
      "redis":   { "Driver": "redis",   "ConnectionString": "localhost:6379", "VisibilityTimeoutSeconds": "300" },
      "backup":  { "Driver": "redis",   "ConnectionString": "backup-redis:6379" },
      "file":    { "Driver": "file",    "Path": "storage/queue" },
      "sync":    { "Driver": "memory" }
    }
  }
}
```

Each store's own `"Driver"` key says which backend handles it - **two stores can use the same driver
type with different settings** (`redis` and `backup` above are both Redis, pointing at different
servers), which is exactly what the driver-registration helper (`AddQueueDriver`, internal to
`Naravel.Queue`) was built to support.

**Queue names with the `file` driver.** The file driver uses the queue name as the folder name under its
`Path`, so the name must be portable: ASCII letters, digits, `_` and `-`, and `.` only between two other
characters (`emails`, `high-priority`, `mail.high`). Any other name (empty, `.`, `..`, a space, `:`, a path
separator, a control character, a letter outside ASCII, or a Windows device name such as `con`, `nul`, `aux`, `com1` or `lpt1`, in any letter case and also with an
extension such as `nul.high`) throws an `ArgumentException` with `ParamName` `queue`
before any folder is made; the driver never alters a name, so no name can leave the `Path` and no name is changed into another one.
The device names are rejected on every host, so a name that works on Linux also works on Windows. A file system that ignores letter case (Windows, and macOS by default) still treats `Emails` and `emails` as one
folder, so choose queue names that differ by more than letter case.

**Visibility timeout and `SizeAsync` with the `file` driver.** `VisibilityTimeoutSeconds` (default 300) must be greater than zero: with zero
or a negative value every reservation would count as expired at once, and a second worker could take a job while the first still runs it.
`new FileQueueDriver(path, timeout)` throws `ArgumentOutOfRangeException` (`ParamName` `visibilityTimeout`) for such a timeout, and a store whose
`VisibilityTimeoutSeconds` is zero, negative or NaN throws `InvalidOperationException`, naming the store and the setting, when the store is first
resolved (for example by `Connection(...)`) and not when `AddFileDriver` runs; no folder is made in either case.
`GetSizesAsync` lists pending and reserved files in one synchronous pass, classifies pending files by their availability
timestamp, and reports reserved files separately. A token that is already cancelled returns a cancelled task before
any folder is made, and a token cancelled during the listing stops it after the file being read, although the operating
system cannot interrupt a listing that has begun.

**Corrupt files with the `file` driver.** Push and reclaim writes use a same-volume temporary file followed by an
atomic move, so a `.tmp` sibling is never treated as a job. A malformed or null completed file is moved from
`pending` or (when expired) `reserved` to that queue's `quarantine` folder; it is not rescanned as a job. Configure
`QuarantineMaxBytes` (default `104857600` bytes per queue) and `QuarantineRetentionDays` (default `30`) under
`NaravelQueue:Stores:<store>`. Both must be positive. When the cap is exceeded, oldest entries are removed first; an
individual record larger than the cap is retained alone rather than discarded. Retention is enforced lazily when a
record is quarantined or an operator lists quarantine, not by a background timer.

`FileQueueDriver.ListQuarantinedAsync(queue, cancellationToken)` returns file names only and removes expired files.
After repairing a quarantined envelope, `RequeueQuarantinedAsync(queue, fileName, cancellationToken)` atomically moves
it back to its original pending name; it returns `false` if the name is missing or expired and throws
`InvalidDataException` if the envelope is still invalid or belongs to another queue.
`PurgeQuarantineAsync(queue, cancellationToken)` removes quarantined files and returns the number removed. These
operator methods are specific to `FileQueueDriver`; they do not expose payloads. Warnings use a fixed corruption
reason and the `Naravel.Queue.File` metric/span tags are bounded to operation and result.

**Visibility timeout with the `database` and `redis` drivers.** The same rule applies: `VisibilityTimeoutSeconds` (default 300) must be greater than zero, because with zero or a negative value every reservation would count as expired at once. `new DatabaseQueueDriver<TContext>(factory, timeout)` and `new RedisQueueDriver(connection, timeout)` throw `ArgumentOutOfRangeException` (`ParamName` `visibilityTimeout`) for such a timeout, and a store whose `VisibilityTimeoutSeconds` is zero, negative or NaN throws `InvalidOperationException`, naming the store and the setting, when the store is first resolved and not when `AddDatabaseDriver` or `AddRedisDriver` runs. The Redis registration checks the setting before it opens a connection. Zero never means "turn reclaiming off"; a value that is not a number at all still throws `FormatException`.

**Cancellation with the Redis drivers (`RedisQueueDriver`, `RedisBatchRepository`, `RedisFailedJobStore`).** StackExchange.Redis takes no `CancellationToken`, so the token is a check before a command is sent and nothing more: a token that is already cancelled throws `OperationCanceledException` and no request is made. Once a command has been sent, its answer is awaited and the token no longer matters, even if it is cancelled in the meantime, so the caller always learns whether the push, acknowledgement, release or failure took effect (owner decision AD-020, option A). A wait that was cancelled and hid the outcome could make a caller repeat something that had already happened. A command that has been sent cannot be rolled back by a token. Every change to the state of a queue (push, pop, acknowledge, release, fail) is one Lua script, so it is applied completely or not at all; registering a batch is two commands (the batch hash, then the index entry) that are sent without a token check between them, so a cancellation cannot leave one without the other. `GetSizesAsync` sends thirteen read-only counts (ten priority lists, due and future delayed scores, and reserved) and checks the token before each, so a cancelled caller stops between requests. Terminal batch callbacks are different: they receive the token, and a callback group that was cut short is run again at the next `ResumePendingCallbacksAsync` (callbacks are at-least-once).

### Queue sizes

`IQueueDriver.GetSizesAsync(queue, cancellationToken)` returns `QueueSizes` with `Ready`, `Delayed`, and nullable
`Reserved` counts. `SizeAsync` is the pending-work total, `Ready + Delayed`; reserved work is excluded. A timed-out
reservation may still be counted as reserved until its driver reclaims it. Counts are snapshots, not a transactional
view, so a queue changing during measurement can make the values differ slightly.

| Driver | `Ready` | `Delayed` | `Reserved` | Accuracy |
|---|---|---|---|---|
| Memory | Unreserved messages due now | Unreserved messages with a future `AvailableAt` | Reserved messages | Exact within the in-process snapshot |
| File | Pending files due now | Pending files with a future availability timestamp | Reserved files | Directory snapshot; concurrent file moves may change the result |
| Database | Unreserved, non-failed rows due now | Unreserved, non-failed rows with a future `AvailableAt` | Reserved, non-failed rows | Separate database counts; not an atomic snapshot |
| Redis | Ready lists plus due delayed scores | Future delayed scores | Reserved sorted set | Separate Redis counts; not an atomic snapshot |
| RabbitMQ | Ready queue message count | Delay queue message count | `null` | Approximate, non-atomic passive-declare counts |
| Kafka | `-1` (unavailable) | `0` (delayed delivery is unsupported) | `null` | Use Kafka consumer-group lag tooling for an approximate broker-side view |

Kafka preserves its existing unavailable sentinel: `SizeAsync` therefore returns `-1`. Custom `IQueueDriver`
implementations must add `GetSizesAsync`; update `SizeAsync` to count only ready plus delayed work.

### Direct driver pushes

When calling a built-in `IQueueDriver.PushAsync` with a manually constructed `QueuedMessage`, default
`CreatedAt` and `AvailableAt` values are filled from that driver's `TimeProvider`. Explicitly supplied timestamps are
preserved. Set `AvailableAt` to a future time when scheduling a delayed message.

## The same job on Redis, with worker settings

The quickstart job again, with the Redis driver and explicit worker settings.

```csharp
using Naravel.Queue.Jobs;
using Naravel.Queue.Extensions;

public class SendWelcomeEmailJob : Job
{
    public string ToEmail { get; set; } = default!;
    public SendWelcomeEmailJob() { }                       // required for deserialization
    public SendWelcomeEmailJob(string toEmail) => ToEmail = toEmail;

    public override Task HandleAsync(JobContext context, CancellationToken ct)
    {
        Console.WriteLine($"Sending to {ToEmail} (attempt {context.Attempt}/{context.MaxAttempts})");
        return Task.CompletedTask;
    }
}

// Program.cs
builder.Services.AddQueue(builder.Configuration).AddRedisDriver(builder.Configuration);
builder.Services.AddQueueWorker(w => { w.Queues = new[] { "default" }; w.Concurrency = 4; });

var dispatcher = app.Services.GetRequiredService<IJobDispatcher>();
await dispatcher.DispatchAsync(new SendWelcomeEmailJob("ali@example.com"));
```

`DispatchAsync` returns the message id as `string?`. It is `null` only when the job is an `IUniqueJob` and an identical job is already pending or
running (the dispatch was rejected and nothing was queued). See [queue-coordination](queue-coordination.md#unique-jobs-iuniquejob).

## Job registration

Dispatching a job registers its CLR type in the current process. A worker-only process must register every job it can
receive. By default, the registry uses `Type.FullName`; use an explicit alias to keep queued payloads valid when a CLR
type is renamed:

```csharp
builder.Services.AddJob<SendWelcomeEmailJob>("mail.welcome");
// Or: [Job("mail.welcome")] on the job type, then AddJobsFromAssembly(...).
```

Use `Naravel.Queue.Serialization` when applying the `[Job]` attribute.

Only registered aliases are resolved. Assembly-qualified names in existing payloads are not resolved automatically;
deployments with queued legacy messages must register an explicit compatibility alias before upgrading. JSON source
generation can be enabled per job with `AddJob<TJob>(jsonTypeInfo)`.

### Redis Cluster compatibility

`Naravel.Queue.Redis` is not supported on Redis Cluster: its multi-key Lua scripts do not use a shared hash tag, so
their keys can fall in different hash slots and fail with `CROSSSLOT`. See the
[Redis package's source-backed script list](../nuget/Naravel.Queue.Redis.md#redis-cluster-compatibility).

## Observability and testing

Queue emits `naravel.queue.processed`, `naravel.queue.failed`, and `naravel.queue.retried` counters,
plus the `naravel.queue.processing.duration` histogram through the `Naravel.Queue` meter. The
`Naravel.Queue` activity source creates a consumer span and restores W3C `traceparent`/`tracestate`
from the queued envelope. Metrics do not include job IDs or payload values.

Use `QueueFake` from `Naravel.Queue.Testing` in application tests to assert dispatch without starting
a worker or broker:

```csharp
var queue = new QueueFake();
await queue.DispatchAsync(new SendWelcomeEmailJob("a@x.com"));
queue.AssertDispatched<SendWelcomeEmailJob>();
```

`AssertChained<TJob>()` verifies jobs in a dispatched chain.

## Examples

### Fluent dispatch options

```csharp
await dispatcher.DispatchAsync(new SendWelcomeEmailJob("ali@example.com"), options => options
    .OnConnection("backup")        // pick a specific store by name
    .OnQueue("emails")             // pick a queue within that store
    .DelayFor(TimeSpan.FromMinutes(5))
    .WithPriority(9)               // 0-9, higher runs first on the same queue
    .WithMaxAttempts(5));
```

### Retry with backoff

```csharp
public class ChargeCardJob : Job
{
    public override int MaxAttempts => 5;
    public override TimeSpan[] Backoff => new[]
    {
        TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)
    };

    public override Task HandleAsync(JobContext context, CancellationToken ct) { /* ... */ return Task.CompletedTask; }

    public override Task FailedAsync(JobContext context, Exception exception, CancellationToken ct)
    {
        // called once, after the last attempt is exhausted
        return Task.CompletedTask;
    }
}
```

> **Backoff on Kafka:** the Kafka driver cannot hold one job back without holding back the whole queue, so a retry
> there runs immediately and the `Backoff` is not applied (the worker logs this once per job type). Use Redis,
> Database or RabbitMQ for spaced retries. Details: [Kafka: no delayed delivery](#kafka-no-delayed-delivery).

### Chaining (static and dynamic)

```csharp
// Static: each step only runs if the previous one succeeded.
await dispatcher.Chain(
    new GenerateInvoiceJob(orderId),
    new SendInvoiceEmailJob(orderId)
).DispatchAsync();

// Dynamic: the job itself decides what runs next.
public override Task HandleAsync(JobContext context, CancellationToken ct)
{
    context.Then(new SendInvoiceEmailJob(orderId));
    return Task.CompletedTask;
}
```

### Batching

```csharp
var batch = await dispatcher.BatchAsync(
    jobs: new IJob[] { new SendWelcomeEmailJob("a@x.com"), new SendWelcomeEmailJob("b@x.com") },
    batchConfigure: b => b.OnCompleted = (batch, ct) =>
    {
        Console.WriteLine($"{batch.CompletedJobs} succeeded, {batch.FailedJobs} failed");
        return Task.CompletedTask;
    });
```

A batch needs at least one job: a batch is finished by the jobs that finish, so an empty one would never finish and its
callbacks would never run. `BatchAsync` throws `ArgumentException` for an empty sequence before it registers a batch or
pushes a message; check the sequence first when it can be empty.

The default batch repository is in-memory. For state shared across workers and restarts, register
`AddDatabaseBatchRepository<AppDbContext>()` or `AddRedisBatchRepository("redis")`. The Database
`ConfigureQueueJobs()` mapping also includes the `QueueBatches` and `QueueBatchesMembers` tables. Persistent repositories do
not store delegates; register a typed handler under an explicit alias and persist only its JSON
payload:

```csharp
var callbacks = new BatchCallbackRegistry();
callbacks.Register<string>("mail.batch-finished", (batch, note, ct) => SendSummaryAsync(batch, note, ct));
builder.Services.AddSingleton(callbacks);

await dispatcher.BatchAsync(jobs, batchConfigure: options =>
  options.Then("mail.batch-finished", "invoice batch complete").Finally("mail.batch-finished", "finished"));
```

Use `Catch(alias, payload)` for failed batches and `Finally(alias, payload)` for either outcome.
`AllowFailures = true` lets remaining jobs continue after a permanent failure; otherwise the batch
is cancelled and not-yet-started jobs are acknowledged without execution. Explicit cancellation
uses `IBatchRepository.CancelAsync(batchId, cancellationToken)`. Callbacks are at-least-once across
process crashes and should be idempotent. Several application instances recovering the same finished
batch may invoke a callback concurrently, so handlers must be safe for concurrent duplicate calls. A
callback failure leaves its completion state pending so the next worker startup can retry it.

**Batch publication recovery.** `BatchAsync` persists the batch and every member as `Dispatching`
before the first queue write. Member message ids are deterministic (`{batchId}-{zeroBasedIndex}`).
If publication stops partway through, it throws `PartialBatchDispatchException` with the batch id
and payload-free member states; publication is not atomic across brokers. Call
`AddQueueBatchReconciler()` to run the hosted recovery service. It scans every 5 seconds by default
and considers a batch after it has remained in `Dispatching` for 30 seconds. The reconciler retries
only members still marked `Dispatching`.

The default batch lock is process-local. For several application instances, register
`AddQueueCoordination()` with a shared Cache lock provider (for example Redis); it supplies the same
owner-aware, optionally fenced lock contract to initial publication and reconciliation. The
Database queue driver deduplicates a repeated batch publication by message id. Other drivers are
at-least-once: if a broker accepted a message but the state update did not complete, a duplicate
delivery is possible, so batch jobs must be idempotent. Custom `IBatchRepository` implementations
must persist dispatch members and implement the reconciliation and message-id settlement methods.

**Batch history.** The Redis and the database repository keep every batch they have registered, and a
starting worker reads all of them to find callbacks that were not delivered, so the history only grows
and each worker start costs more. Nothing deletes it on its own, because how long a finished batch must
stay (for an audit, for support) is your decision. Both repositories implement `IPrunableBatchRepository`
(the in-memory one does not); call it on the schedule you choose, for example from a scheduled task:

```csharp
if (provider.GetRequiredService<IBatchRepository>() is IPrunableBatchRepository history)
{
    var deleted = await history.PruneFinishedAsync(cancellationToken);
}
```

`PruneFinishedAsync` deletes a batch only when every job is counted (completed, failed or cancelled)
**and** every callback group that applies has run: the `Finally` callbacks, and either the `Catch`
callbacks (a job failed) or the `Then` callbacks (no job failed and the batch was not cancelled). A
batch that is still running, or that is finished but has a callback that failed or has not run, is never
deleted, so `ResumePendingCallbacksAsync` still finds it after a restart. The repository does not store
when a batch finished, so there is no minimum age: the call removes every batch that qualifies at that
moment. On Redis each batch is one Lua script that checks it and deletes its hash, then its index entry
is removed; an index entry whose hash is already gone is removed as well and is not counted. The database
repository runs one `DELETE` statement. The token is checked before each request is sent (see
"Cancellation with the Redis drivers").

### Runtime `Extend` (a driver not known at startup)

```csharp
var manager = app.Services.GetRequiredService<QueueManager>();
manager.Extend("test-double", provider => new MyInMemoryTestDriver());
await dispatcher.DispatchAsync(new MyJob(), o => o.OnConnection("test-double"));
```

### Multiple workers, priority separation

```csharp
builder.Services.AddQueueWorker(w => { w.Connection = "redis"; w.Queues = new[] { "high" }; w.Concurrency = 8; });
builder.Services.AddQueueWorker(w => { w.Connection = "redis"; w.Queues = new[] { "default" }; w.Concurrency = 2; });
```

Worker lifecycle can be bounded with `StopWhenEmpty`, `MaxJobs`, and `MaxRuntime`; `Rest` controls
the delay after an empty poll. `MaxJobs` is shared across a worker's concurrent loops, and
`MaxRuntime` stops new reservations without cancelling an active job. The existing
`SleepWhenEmpty` property remains an alias for `Rest`.

### Database driver setup

```csharp
builder.Services.AddDbContextFactory<AppDbContext>(o => o.UseSqlite("Data Source=queue.db"));
builder.Services.AddDatabaseDriver<AppDbContext>(builder.Configuration);
```

```csharp
public class AppDbContext : DbContext
{
    public DbSet<JobRecord> QueueJobs => Set<JobRecord>();
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ConfigureQueueJobs();
}
```
Then create and apply an EF Core migration. **EF Core migrations are the production path** for every provider.

#### SQLite script and development/test helper

For development, tests and tooling on SQLite, `QueueSchema` ships the DDL for `QueueJobs`, `QueueFailedJobs`,
`QueueBatches` and `QueueBatchesMembers` (also kept as `src/Naravel.Queue.Database/Schema/sqlite.sql`, so it can be run
with the `sqlite3` CLI):

```csharp
// Opt-in: nothing creates tables on its own.
await using var db = await factory.CreateDbContextAsync();
await QueueSchema.EnsureSqliteSchemaAsync(db, app.Environment);   // CREATE TABLE IF NOT EXISTS ...
```

- The helper only runs when the environment is `Development`, `Test` or `Testing`; any other environment throws
  `InvalidOperationException` and creates nothing. It also requires the SQLite provider.
- It is idempotent, so calling it on every start of a development database is safe.
- The script assumes the date columns of `JobRecord` are stored as UTC ticks (`INTEGER`), because SQLite cannot compare
  `DateTimeOffset` values stored as text in the polling query. Add this to your context:

```csharp
var utcTicks = new ValueConverter<DateTimeOffset, long>(v => v.UtcTicks, t => new DateTimeOffset(t, TimeSpan.Zero));
modelBuilder.Entity<JobRecord>().Property(j => j.CreatedAt).HasConversion(utcTicks);
modelBuilder.Entity<JobRecord>().Property(j => j.AvailableAt).HasConversion(utcTicks);
modelBuilder.Entity<JobRecord>().Property(j => j.ReservedAt).HasConversion(utcTicks);
modelBuilder.Entity<JobRecord>().Property(j => j.FailedAt).HasConversion(utcTicks);
```

- The script uses the default table names. If you pass other names to `ConfigureQueueJobs(tableName)`, use migrations.
- A test keeps the script and the model in step: it compares the script's columns with the model's mapped columns.

### Failed jobs

`AddQueue()` registers an in-memory failed-job store by default. For persistence, register either
`builder.Services.AddDatabaseFailedJobStore<AppDbContext>()` or
`builder.Services.AddRedisFailedJobStore("redis")`. `ConfigureQueueJobs()` also maps the
`QueueFailedJobs` table; create and apply a migration after adding it. The Redis store uses the
selected Redis queue connection and the `netqueue:failed-jobs` hash by default.
With the default in-memory store a failed job is kept only until the process ends; the Redis driver itself keeps no copy of it: a job that exhausted its attempts is removed from the queue's keys and the failed-job store is the record of it. Earlier versions also pushed each failed job onto a list `netqueue:<queue>:failed` that nothing read or trimmed; those lists are not touched, so delete them yourself once you have checked that you do not need them.

Use `FailedJobManager` to inspect and manage terminal failures:

```csharp
var failed = app.Services.GetRequiredService<FailedJobManager>();
var records = await failed.ListAsync(cancellationToken);
await failed.RetryAsync(records[0].Id, cancellationToken);
```

`RetryAllAsync` reports successful retries and IDs that could not be published. `ForgetAsync` removes
one stored failure; `FlushAsync` removes all stored failures without dispatching them. A retry
publishes the original envelope to its original connection and queue with a new message ID, a
reset attempt count and a cleared `BatchId`, then removes the failed record after publish succeeds.
A retried job runs as independent work and does not alter any earlier batch counts or terminal state.
This is at-least-once: a process crash between publishing and removing the record can cause a
duplicate retry. Job handlers should remain idempotent.

## Crash recovery

Redis, File and Database drivers return a job to the queue when its worker disappeared for longer
than `VisibilityTimeoutSeconds` (default 300 - set it above your longest job). The Memory driver is
in-process only, so there is nothing to recover from. Kafka and RabbitMQ rely on the broker's own
redelivery, which Naravel does not count; see [Attempt accounting by driver](#attempt-accounting-by-driver).

### Reservation-aware terminal operations

Every `PopAsync` stamps the message with a fresh `QueuedMessage.ReservationId`. Reservation-aware `TryAckAsync` and
`TryFailAsync` report whether that exact delivery was still current. Redis, File and Database compare the token with
stored state; Memory checks it under its in-process lock; RabbitMQ associates it with the channel delivery; Kafka
associates it with the pending offset. A stale terminal operation cannot acknowledge or fail a newer reservation, and
the worker does not release a unique-job lock unless terminal confirmation succeeds. Redis, File and Database also
clear the stored token when an expired reservation is reclaimed. Legacy envelopes without a token retain the
driver-specific legacy behavior. Delivery remains at-least-once.

Unique jobs also carry an opaque `UniqueOwnerToken` in the same envelope. It is generated once at dispatch and
preserved through retries; `ReservationId` changes on each delivery. The 0.3.0 Database schema already has
`ReservationId`; do **not** add it again. The new Database columns are nullable
`UniqueOwnerToken varchar(64)` and `ReservationExpiresAtTicks bigint` (use `TEXT` and `INTEGER` on SQLite).
For rows queued by 0.3.0, backfill `UniqueOwnerToken` from the message id, which was the old unique-job owner id:

```sql
ALTER TABLE QueueJobs ADD UniqueOwnerToken varchar(64) NULL;
ALTER TABLE QueueJobs ADD ReservationExpiresAtTicks bigint NULL;
UPDATE QueueJobs SET UniqueOwnerToken = Id WHERE UniqueOwnerToken IS NULL;
```

The migration must also replace the old polling index and create `QueueBatchesMembers` for durable batch
publication recovery. This short snippet is not the complete production migration: generate the full EF Core
migration using `modelBuilder.ConfigureQueueJobs()`, including the member table's keys and indexes.
See the [0.3.0 to 0.4.0 migration guide](../migration/0.3-to-0.4.md#database-queue-schema-migration)
for the full provider-specific and one-time SQLite steps.

Apply the schema migration **before** deploying 0.4.0, but only after every 0.3.0 worker has stopped and drained.
The 0.4.0 Database driver treats a row with non-null `ReservedAt` and null
`ReservationExpiresAtTicks` as stale and reclaims it on its first poll. Check
`SELECT COUNT(*) FROM QueueJobs WHERE ReservedAt IS NOT NULL` and settle or deliberately abandon any
remaining reservations before starting a 0.4.0 worker. Otherwise a still-running 0.3.0 job may be delivered
again and execute concurrently. For SQLite, use `INTEGER` for `ReservationExpiresAtTicks`.
Fencing does not make a long job safe: it still runs twice if it exceeds the visibility timeout, so keep
`VisibilityTimeoutSeconds` above your longest job.

### A reserved message is never left behind

Between taking a message from the queue and calling `HandleAsync`, the worker checks whether the job's batch was
cancelled, opens a DI scope, resolves the `IQueueEventListener` services and tells them the job is starting,
deserializes the payload and builds the middleware chain. Each of those can throw: the batch store is down, a listener
or middleware constructor fails, the payload no longer deserializes, the job alias is unknown, a decryption fails.
Each one now takes the same path as a job that threw: the attempt is counted, the message is released with a backoff
on drivers that can delay (the job's own `Backoff` once the job exists, otherwise 5 seconds per attempt up to 60), and
after `MaxAttempts` the failure is recorded in the failed-job store and the driver. Before this, such a message stayed
reserved: until the visibility timeout on Redis, File and Database, until the process ended on Memory, until the channel
closed on RabbitMQ, and until a restart or rebalance on Kafka.

Three rules close the remaining gaps:

- **Settling can fail too.** If the release, the failed-job store or the driver's fail call throws while the worker is
  settling a message, the worker hands the message back once more, without counting another attempt. On a shutdown it
  hands it back immediately; for any other error it waits one `Rest` on drivers that can delay, so a broken store is not
  hit in a loop. If that fails as well, the worker logs an error and the message stays reserved until the driver
  reclaims it (the visibility timeout) or the broker redelivers it (see
  [Attempt accounting by driver](#attempt-accounting-by-driver)).
- **A settled message is not touched again.** Once a message was acknowledged, released or failed, a later error (for
  example the batch store failing while a skipped or batch-cancelled job is being counted) is only logged. It is never
  routed back into the retry path, which would put a finished job on the queue again.
- **Stopping never cancels the hand-back.** The release that gives back a message the worker will not process (the
  worker reached `MaxJobs` or `MaxRuntime`, or the host is stopping) ignores the stopping token, because a driver that
  honours its token would otherwise throw and leave the message reserved.

A pre-execution failure counts as an attempt, like any other failure, so a permanent one (a payload that can never be
deserialized) ends in the failed-job store after `MaxAttempts`. An unknown job alias is retried too, because during a
rolling deployment another worker may know it. Redis, File and Database fence the hand-back to the reservation: if
another worker already owns the message, the call changes nothing.

## Delivery guarantee: at-least-once

A job can run more than once (worker crash, visibility timeout, a failed acknowledgement), so jobs
must be idempotent. Chain follow-ups are published *before* the current job is acknowledged, so a
chain is never silently lost - but that also means a follow-up could be published twice if the
process crashes between publishing it and acknowledging the original job. Design accordingly. The RabbitMQ driver
uses the same order for a retry and for a failed job: the replacement is confirmed by the broker before the original
delivery is acknowledged, so a crash in between duplicates the job and does not lose it.

Reclaiming an expired Database, Redis, or File reservation increments the stored attempt count.
When that count reaches `MaxAttempts`, the worker records a permanent failure without executing
the job again. Set `Job.Timeout` for a per-job limit; the worker uses the smaller of that value and
`QueueWorkerOptions.JobTimeout`. Cancellation is cooperative; handlers that ignore their token may
continue running.

### Dispatch and the database transaction (transactional enqueue)

`IJobDispatcher.DispatchAsync` pushes immediately, so a job is **not** part of your database transaction: if the process dies after the commit and before the dispatch, the job is lost; if you dispatch first and the transaction rolls back, the job runs for data that does not exist. With the Database queue you can close both gaps (PDR-023): add the job to your own `DbContext` and let one `SaveChanges` commit both.

```csharp
services.AddNaravelDatabaseEnqueuer();                    // Naravel.Queue.Database
// Or services.AddNaravelDatabaseEnqueuer("orders-db") when multiple Database stores are configured.

db.Orders.Add(order);
enqueuer.Enqueue(db, new SendReceiptJob(order.Id));       // tracked only; nothing is sent yet
await db.SaveChangesAsync();                              // the order and the job commit together, or neither
```

The context must map the jobs table (`ConfigureQueueJobs`). The same holds inside an explicit transaction or the EF adapter's shared connection. The existing database worker is the relay. `AddNaravelDatabaseEnqueuer()` binds to the configured default only when that store is the sole configured Database store; otherwise pass its name explicitly. The selected store is persisted in the job envelope so chain continuations and failed-job retries stay on the same backend. A `Job.Connection` or `DispatchOptions.OnConnection` that names a different store throws `InvalidOperationException`. Store selection is validated when the host starts. Limits: `IUniqueJob` is rejected (its gate is in the cache), chains and batches are not supported, and delivery is still at-least-once, so keep jobs idempotent as below. For Redis, Kafka and RabbitMQ there is no outbox yet: dispatch after the commit and accept the documented gap.

### Idempotent jobs

Delivery is at-least-once, so a job that changes money, stock or any external state must be safe to run twice. Naravel does **not** ship an idempotency-key store or a stored job result. Two features look similar and are not:

- `IUniqueJob` (see [queue-coordination](queue-coordination.md#unique-jobs-iuniquejob)) rejects a *second dispatch* while an identical job is pending or running. It does not stop a *redelivery* of the same message, and once the job finishes the key is free again.
- `WithoutOverlapping` and the other coordination middleware reduce concurrent execution and duplicates, but they do not make a job run exactly once.

The reliable pattern is to record a unique operation key **in the same database transaction as the business change**. A redelivered job finds the key and does nothing; two concurrent deliveries are separated by the unique key.

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Naravel.Queue.Jobs;

// 1. A table whose primary key is the operation key. The unique key is what makes a second delivery harmless.
public class ProcessedOperation
{
    public string Key { get; set; } = default!;
    public DateTimeOffset ProcessedAt { get; set; }
}
// AppDbContext: public DbSet<ProcessedOperation> ProcessedOperations => Set<ProcessedOperation>();
// OnModelCreating: modelBuilder.Entity<ProcessedOperation>().HasKey(x => x.Key);

// 2. The job carries the caller's key (for example a client-generated transaction id).
public class DepositJob : Job
{
    public string UserId { get; set; } = default!;
    public decimal Amount { get; set; }
    public string TransactionId { get; set; } = default!;

    public DepositJob() { }                                    // required for deserialization
    public DepositJob(string userId, decimal amount, string transactionId)
        => (UserId, Amount, TransactionId) = (userId, amount, transactionId);

    public override async Task HandleAsync(JobContext context, CancellationToken ct)
    {
        var db = context.Services.GetRequiredService<AppDbContext>();   // one scope per job execution
        var key = $"deposit:{TransactionId}";

        if (await db.ProcessedOperations.AnyAsync(x => x.Key == key, ct))
            return;                                                      // a previous delivery already did the work

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.ProcessedOperations.Add(new ProcessedOperation { Key = key, ProcessedAt = DateTimeOffset.UtcNow });
        await db.Users.Where(u => u.Id == UserId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.Balance, u => u.Balance + Amount), ct);   // atomic in the database
        try
        {
            await db.SaveChangesAsync(ct);                               // inserts the key; the unique key rejects a duplicate
            await tx.CommitAsync(ct);                                    // the key and the balance change commit together
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Another delivery of the same operation won the race; the transaction is rolled back, so nothing was applied twice.
        }
    }

    // Provider specific: SQL Server error 2601/2627, PostgreSQL SQLSTATE 23505, SQLite constraint error.
    private static bool IsUniqueViolation(DbUpdateException ex) => /* inspect ex.InnerException for your provider */ false;
}

// 3. Dispatch with a key the client generated once; retries of the same request reuse it.
await dispatcher.DispatchAsync(new DepositJob("user-123", 100m, transactionId));
```

Notes:

- The check before the transaction is only a fast path. The unique key is what guarantees correctness when two deliveries run at the same time.
- Use an atomic update (`ExecuteUpdateAsync`, or a row lock) instead of "read the balance, add, save": that read-modify-write loses updates under concurrency.
- Keep the key stable across retries of the same business operation (a client-supplied id), never a value generated inside the job.
- Delete old `ProcessedOperation` rows after the longest period in which a duplicate can still arrive.
- Calls to external systems (payment providers, mail) are outside your transaction: pass them the same operation key as their own idempotency key where they support one.

#### Startup validation of the visibility timeout

For drivers that reclaim expired reservations (Database, Redis, File) the worker checks the driver's
visibility timeout when it starts:

- **Error:** the visibility timeout is shorter than `QueueWorkerOptions.JobTimeout`. The job would be
  reclaimed and executed a second time while it is still allowed to run, so `StartAsync` throws an
  `InvalidOperationException` (the host fails to start) and the error is logged.
- **Warning:** `QueueWorkerOptions.MaxJobTimeout` is set and the visibility timeout is shorter than
  `MaxJobTimeout + VisibilityMargin` (10 seconds by default). Set `MaxJobTimeout` to the longest
  `Job.Timeout` you use; when it is unset no such warning is produced.
- A job whose own `Job.Timeout` is longer than the visibility timeout minus the margin still logs a
  warning when it is first processed.
- Drivers without a visibility timeout (Memory, RabbitMQ, Kafka) are not validated.

`VisibilityMargin` replaces the earlier `VisibilityTimeoutMargin` name.

### Attempt accounting by driver

`QueuedMessage.Attempts` is stored on the message envelope. There are two ways it can change:

- **Worker-initiated retry** (the job threw): the worker adds one and releases the message. Every driver
  must hand the next delivery exactly that value, and `Release` itself never adds another. The shared driver
  contract tests assert this across consecutive retries, and a worker test asserts one increment per failure.
  When the count reaches `MaxAttempts` the worker records the failure in the failed-job store and calls the
  driver's `FailAsync`.
- **Crash or expired-reservation redelivery** (the worker disappeared): counted only by drivers that track
  reservations themselves.

| Driver | Worker-initiated retry | Crash / expired-reservation redelivery |
|---|---|---|
| Memory | counted | not applicable (in-process) |
| File, Database, Redis | counted | **counted** when the visibility timeout expires |
| RabbitMQ | counted (a new message carrying the updated count is published and confirmed by the broker, and only then is the delivery acknowledged) | **not counted** |
| Kafka | counted (the job is produced again to the tail of the topic for immediate delivery, with no backoff, and the original offset is committed) | **not counted** |

On RabbitMQ and Kafka, a message whose worker died before acknowledging it is redelivered by the broker
(unacknowledged deliveries are requeued when the channel or connection closes; an uncommitted Kafka offset is
read again after a restart or rebalance). That is at-least-once delivery, and Naravel's `Attempts` does not
change. A job that kills the whole process every time it runs (for example an out-of-memory crash) can therefore
be redelivered without limit on these two drivers. Mitigate it with idempotent jobs, `Job.Timeout`, process
memory limits, and alerts on repeated worker restarts or growing consumer lag.

Jobs that exhaust `MaxAttempts` are also published to `netqueue.failed.<queue>` (RabbitMQ) or the
`netqueue-<queue>-failed` topic (Kafka). Naravel never consumes these; inspect them with broker tooling and use
`FailedJobManager` to retry.

On RabbitMQ, a retry and a failed job publish their replacement message first, on a channel with publisher
confirmations, wait until the broker has confirmed it, and only then acknowledge the original delivery. If the
process stops between the two, the broker redelivers the original and the job runs or fails again: a duplicate,
never a loss. If the broker refuses the replacement (a nack, a return or a closed connection), the call throws and the
original stays unacknowledged: the driver keeps it, so a later hand-back can still settle it, and the broker
redelivers it when its channel closes. The worker logs the error and keeps running. Before this order was fixed
(audit finding RQM-001) the original was acknowledged first, so a stop between the two steps lost the job.

#### RabbitMQ: broker-side delivery limit and dead-lettering

Checked against the RabbitMQ [quorum queue](https://www.rabbitmq.com/docs/quorum-queues) and
[dead letter exchange](https://www.rabbitmq.com/docs/dlx) documentation on 2026-10-11:

- Quorum queues support a delivery limit: the policy key `delivery-limit` or the queue argument `x-delivery-limit`.
  The default is 20 since RabbitMQ 4.0. A message returned more times than the limit is dropped, or dead-lettered
  when a dead letter exchange is configured. From RabbitMQ 4.3 the limit counts failed deliveries (for example a
  client crash or lost connection, and `basic.reject`) and not a plain requeue with `basic.nack`; earlier versions
  counted every acquisition, so check your broker version.
- A dead letter exchange is set with the policy key `dead-letter-exchange` or the queue argument
  `x-dead-letter-exchange`; the argument overrides the policy. Messages are dead-lettered on rejection without
  requeue, TTL expiry, a queue length limit, and the quorum delivery limit.
- The queue type is chosen when the queue is declared (`x-queue-type`) and cannot be set or changed by a policy.
  `x-max-priority` applies to classic queues only and is ignored by quorum queues; strict quorum priorities exist
  from RabbitMQ 4.3.

**Queue type.** By default the driver declares `netqueue.ready.<queue>` as a classic queue with `x-max-priority`, as
before. Set `QueueType` to `Quorum` on the store (and optionally `DeliveryLimit`) to declare it as a quorum queue:

```json
"rabbit": { "Driver": "rabbitmq", "HostName": "localhost", "QueueType": "Quorum", "DeliveryLimit": 5 }
```

A quorum ready queue drops message priorities (RabbitMQ ignores `x-max-priority` there) and is dead-lettered to
`netqueue.failed.<queue>` when a message exceeds the delivery limit, so crash redelivery becomes bounded and the
message is kept for inspection. RabbitMQ fixes the queue type at declaration and rejects a re-declaration with
different arguments, so an existing classic queue must be drained and deleted before you switch (the driver
fails with `PRECONDITION_FAILED` otherwise). `DeliveryLimit` needs `Quorum`. The delay and failed queues stay
classic. Kafka has no broker-side redelivery limit; the committed offset is the only state.

#### Kafka: no delayed delivery

*Decision: PDR-012a (AUDIT D-29), approved 2026-10-13.*

**In short:** the Kafka driver does not delay jobs. A delayed dispatch is rejected with an error, and a failed job is
retried immediately instead of after its backoff. For delayed jobs or spaced retries use Redis, Database or RabbitMQ.

**Why.** Kafka is a log, not a queue. Think of a tape: records are written one after another, and a consumer group
keeps a single bookmark per partition saying "everything before this is done". It cannot skip a record in the middle
and come back to it later. So a record that is not due yet cannot be set aside; everything behind it has to wait too.

Example: three jobs are on one partition, in this order.

1. job A, an email that must run in 60 seconds
2. job B, an SMS that is ready now
3. job C, an invoice that is ready now

Redis, Database and RabbitMQ run B and C immediately and A after 60 seconds. Kafka cannot: A sits at the head, is not
due, and B and C wait behind it for 60 seconds. Earlier versions of the driver did exactly that.

**Why a retry was worse.** When a job fails, the worker puts it back with its backoff (5 to 60 seconds by default).
On Kafka that is a delayed record like job A, so one failing job could silently stall every healthy job in the queue
for up to a minute, with no error anywhere. The old documentation only mentioned long delays, not this case.

**What happens now**

| Case | Behavior |
|---|---|
| `DispatchAsync(job, o => o.DelayFor(...))` or `RunAt(...)` on a Kafka store | rejected with a `NotSupportedException` that names the queue and points here; nothing is produced |
| A job fails and has a `Backoff` | produced again for immediate delivery; the backoff is **not** applied; a warning is logged once per job type; `OnRetryingAsync` reports a zero delay |
| Chains, failed-job retries and batches | unchanged: they are produced without a delay |
| A record already in a topic with a future `AvailableAt` (written by an older preview) | still honored for compatibility; it blocks its partition until due, as before |

Because the retry is immediate, a job that fails for a reason that needs time to clear (a downstream service that is
down) will burn through its `MaxAttempts` quickly on Kafka. Keep such jobs on a store that supports delay, or make
them tolerate the failure inside `HandleAsync`.

`IQueueDriver.SupportsDelayedDelivery` tells the worker (and your own code) whether a driver can delay. It defaults
to `true`; only the Kafka driver returns `false`.

**Alternatives that were considered and rejected**

- *Pause the partition and poll on a timer.* It removes the CPU cost of re-reading the same record, but Kafka still
  cannot skip a record, so the head-of-line blocking stays.
- *One shared delay topic.* The same blocking, one level down, because the head of that topic blocks the rest of it.
- *Delay topics per fixed step (for example 5 s, 30 s, 5 min).* This works, because all records in a topic then have the
  same delay, but it needs more topics, rounds delays up to a step, and a forwarding loop that must itself tolerate
  duplicates after a crash. It is a large piece of concurrent code that needs a live broker to verify, so it is
  deferred to the backlog and will be revisited only if users need delayed jobs on Kafka.
- *Sleeping inside the worker.* It would hold a worker slot and an uncommitted offset, and the delay would be lost on
  restart.

## Limitations

- **Kafka**: retries move to the tail of the topic (order is not preserved); `PopAsync` prioritizes
  up to 256 records already available in one poll batch, but later arrivals are not reordered; a
  delayed delivery is not supported: a delayed dispatch is rejected and a retry runs immediately without its backoff
  ([Kafka: no delayed delivery](#kafka-no-delayed-delivery), PDR-012a); `GetSizesAsync` returns `Ready = -1`,
  `Delayed = 0`, and `Reserved = null`; `SizeAsync` returns -1. Use consumer-group lag tooling for an approximate
  backlog view. Each queue uses its own consumer group
  (`<groupId>-<queue>`), so an idle consumer of one queue cannot stall another queue. **Upgrade note (pre-1.0):**
  the new group ids start from the earliest retained offset, so messages that were already acknowledged under the old
  shared group id may be processed again; drain Kafka queues before upgrading.
  **Polling (D-21, closed):** `PopAsync` no longer blocks a thread. It polls the consumer with a zero timeout and awaits
  a 20 ms delay between polls for up to 200 ms, so an idle poll holds no thread and a cancelled token (worker stop)
  takes effect within about 20 ms. Pops on the same queue are still serialized by an async gate.
- **RabbitMQ**: uses RabbitMQ.Client 7 async operations and a separate channel for each in-flight
  delivery so acknowledgements stay on their originating channel. A long-delay message can hold
  back shorter ones queued after it. Existing ready queues created without `x-max-priority` must be
  deleted and recreated before upgrading the provider.
- **Database**: every store using the `database` driver against the same `DbContext` type shares one
  table with no store/connection column - use different `DbContext` types if you need to tell them
  apart.
- **New stores added after startup are not picked up automatically.** Each `AddXxxDriver()` scans
  configured stores once, at startup, to decide which store names it should register a factory for.
  Changing an *existing* store's settings and reloading configuration works (Naravel.Foundation
  rebuilds the driver); adding a brand-new store name requires a restart. This matches Laravel, which
  also does not let you add a new named connection without a code/config file change and a restart.
- Batch tracking is in-memory by default; use `AddDatabaseBatchRepository<TContext>()` or
  `AddRedisBatchRepository()` for durable multi-process state.
- **Redis aggregate replies:** batch and failed-job hash reads return the whole hash; StackExchange.Redis's default `MaxReplySize` is 2 GiB, and a larger reply fails the connection with a protocol error (see [Redis queue limits](../nuget/Naravel.Queue.Redis.md#limits-and-errors)).

## Errors

**Setup.** Raised when the application starts or when a store is first used.

| When | Exception and message |
|---|---|
| A store lacks a required setting (Redis: `ConnectionString` unless it uses a shared Redis connection; Kafka: `BootstrapServers`) | `InvalidOperationException`: `Naravel.Queue store 'NaravelQueue:Stores:redis' is missing required setting 'ConnectionString'.` |
| No default store is configured, or a store name is unknown | Foundation's errors, see the [Foundation guide](foundation.md#errors). |
| The driver's visibility timeout is shorter than `QueueWorkerOptions.JobTimeout` | `InvalidOperationException`, also logged at error level, so the worker does not start: `Naravel.Queue: visibility timeout 00:01:00 on connection 'redis' is shorter than the worker JobTimeout 00:05:00; a running job would be reclaimed and executed twice. Raise the driver's visibility timeout or lower JobTimeout.` See [startup validation](#startup-validation-of-the-visibility-timeout). |

**Job registration.** The registry is built the first time it is needed, so a duplicate alias surfaces then, not at `AddJob`.

| When | Exception and message |
|---|---|
| Two job types share one alias | `InvalidOperationException`: `Queue job alias 'mail.welcome' is already registered for 'MyApp.OldWelcomeJob'.` |
| The type is not a concrete `IJob` | `ArgumentException`: `'MyApp.IWelcome' must be a concrete IJob type.` |
| An empty alias | `ArgumentException`: `A job alias cannot be empty.` |
| The JSON type info is for another type | `ArgumentException`: `The JSON type info must describe the registered job type.` |
| A worker reads a message whose alias it does not know (a worker-only process that never registered the job, or a renamed class without an alias) | `UnknownJobTypeException`: `Queue job type alias 'mail.welcome' is not registered.` See [job registration](#job-registration). |
| The payload is not a job | `InvalidDataException`: `Queue payload for alias 'mail.welcome' did not deserialize to an IJob.` |

**Dispatching.**

| When | Exception and message |
|---|---|
| An `IUniqueJob` without the coordination package | `InvalidOperationException`: `SendWelcomeEmailJob implements IUniqueJob, but no IUniqueJobGate is registered, so uniqueness cannot be enforced. Call services.AddQueueCoordination() (package Naravel.Queue.Coordination, which needs AddNaravelCache()).` |
| An `IUniqueJob` inside a chain | `ArgumentException`: `ReportJob implements IUniqueJob and cannot be part of a chain: a rejected duplicate would stall the sequence. Dispatch it on its own.` |
| `Chain()` with no job | `ArgumentException`: `A chain must contain at least one job.` |
| `BatchAsync` with no job | `ArgumentException`: `A batch needs at least one job.` (parameter `jobs`; nothing is registered or pushed) |
| A batch callback registered twice | `InvalidOperationException`: `A batch callback is already registered as 'done'.` |
| A worker finishes a batch whose callback alias it never registered | `InvalidOperationException`: `No batch callback is registered as 'done'.` |

**Running.**

| When | What happens |
|---|---|
| A middleware returns without calling `next`, `JobContext.Release` or `JobContext.Skip` | The job is not run and fails with `InvalidOperationException`: `A job middleware returned without calling next and without calling JobContext.Release or JobContext.Skip, so the job was not run. Call one of them, or call next.` |
| `JobContext.Release` with a negative delay | `ArgumentOutOfRangeException`: `The delay cannot be negative.` |
| A job throws | It is retried by `MaxAttempts` and `Backoff`, then goes to the failed-job store; see [Failed jobs](#failed-jobs). |

`QueueFake` assertions throw `InvalidOperationException`:

| Assertion | Message |
|---|---|
| `AssertDispatched<SendWelcomeEmailJob>()` when none was dispatched | `No SendWelcomeEmailJob job was dispatched.` |
| `AssertNotDispatched<SendWelcomeEmailJob>()` when one was | `Expected no SendWelcomeEmailJob job to be dispatched, but 1 was.` (`but 2 were.` for more) |
| `AssertDispatchedCount<SendWelcomeEmailJob>(2)` when one was | `Expected 2 SendWelcomeEmailJob dispatch(es), but found 1.` |
| `AssertChained<SendWelcomeEmailJob>()` when no chain holds one | `No SendWelcomeEmailJob job was found in a dispatched chain.` |

`tests/Naravel.Queue.Tests/DocsExampleTests.cs` runs the quickstart and the registration and `QueueFake` messages above. The other messages come from the source and are not run there. Change one, change the other.

## Testing

`tests/Naravel.Queue.Tests` covers:
- `QueueDriverContractTests` - reusable checks for pop-once, priority, delay, release, failure,
  size, queue isolation and concurrent consumers; run against Memory and File.
- `FileDriverRecoveryTests` - reservation reclaim after a worker crash.
- `WorkerTests` - exactly-once execution, retry until success, permanent failure calling
  `FailedAsync` once, delayed dispatch, static and dynamic chaining (including a chain stopping on
  permanent failure), failed-job retry, timeouts, worker controls, batch cancellation/failure policy,
  and a throwing callback that neither reruns the job nor kills the worker.
- `QueueFakeTests` and `QueueTelemetryTests` - dispatch/chain assertions, Meter instruments, duration
  histogram, and W3C trace context restoration.
- `ManagerIntegrationTests` - the PDR-006 migration: two stores sharing one driver type stay
  isolated, runtime `Extend`, a config reload that changes a store rebuilds its driver, and an
  unrelated reload does not.

`tests/Naravel.Queue.Providers.Tests` reuses the contract for Database (SQLite, always runs), Redis,
RabbitMQ and Kafka. Set `NARAVEL_TEST_REDIS=host:port`,
`NARAVEL_TEST_RABBITMQ=amqp://user:password@host:5672/%2f`, or `NARAVEL_TEST_KAFKA=host:port` to
enable each live test; otherwise xUnit reports it as skipped. Redis tests exercise Lua-backed atomic
state transitions plus persistent failed-job and batch stores. SQLite tests cover retry, batch recovery/
cancellation, reclaim attempts, and trace-envelope persistence. Kafka's offset tracker has unit coverage for out-of-order acknowledgements. Cache
provider tests use `NARAVEL_TEST_REDIS` and `NARAVEL_TEST_MEMCACHED=host:port` in the same way.

The `services` CI job runs live tests with Redis, RabbitMQ, Kafka and Memcached containers. The
`fast` job builds and tests the full solution without external services on Ubuntu, Windows and macOS.
