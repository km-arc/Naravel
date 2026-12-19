# Naravel.Queue.Coordination

[![NuGet](https://img.shields.io/nuget/v/Naravel.Queue.Coordination.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Queue.Coordination)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Queue.Coordination.svg)](https://www.nuget.org/packages/Naravel.Queue.Coordination)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

Optional Naravel.Queue job middleware that coordinates workers through Naravel.Cache locks and rate limits: WithoutOverlapping, RateLimited and ThrottlesExceptions.

| Package | Needs | Providers |
|---|---|---|
| `dotnet add package Naravel.Queue.Coordination` | `Naravel.Queue`, `Naravel.Cache` | A shared Cache provider such as [`Naravel.Cache.Redis`](https://www.nuget.org/packages/Naravel.Cache.Redis) for multiple processes |

## What you get

- **`WithoutOverlapping(key)`** runs one job per key at a time.
- **`RateLimited(limiter, maxAttempts, window)`** allows at most that many jobs per window.
- **`ThrottlesExceptions(maxExceptions, window, backoff)`** stops running a kind of job for a while after repeated exceptions.
- **Unique jobs.** An `IUniqueJob` rejects a duplicate at dispatch.

**Lease-loss limitation:** `WithoutOverlapping` logs lease loss and signals it through the lease cancellation token; a running job that ignores cancellation may continue after expiry and overlap another worker. The lock lease exposes a fencing token where supported, but this middleware does not enforce it at the job's protected resource. Correctness-sensitive resources must atomically reject stale tokens themselves.

**Unique-job ownership:** dispatch persists a stable acquisition identity in the queue envelope and retries reuse it. Each cache lease has a separate generation-specific token for renewal/release; dispatch cleanup uses that token so an expired generation cannot release its replacement. The adapter does not write a second owner-metadata key. The worker releases the lock only after its reservation-aware terminal queue operation succeeds; a stale delivery cannot release the key. If the process stops between terminal confirmation and lock release, the lock remains until its TTL expires. See the [migration guide](https://github.com/km-arc/Naravel/blob/main/docs/migration/0.3-to-0.4.md#unique-job-locks-and-queue-reservations).

## Quick start

Illustrative: the in-memory Cache and Queue stores make this a single-process example.

```json
{
  "Cache": { "Default": "memory", "Stores": { "memory": { "Driver": "memory" } } },
  "NaravelQueue": { "Default": "local", "Stores": { "local": { "Driver": "memory" } } }
}
```

```csharp
using Naravel.Queue.Coordination;
using Naravel.Queue.Dispatch;
using Naravel.Queue.Extensions;
using Naravel.Queue.Jobs;
using Naravel.Queue.Memory;
using Naravel.Queue.Middleware;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelCache(builder.Configuration);
builder.Services.AddQueue(builder.Configuration).AddMemoryDriver(builder.Configuration);
builder.Services.AddQueueCoordination();
builder.Services.AddQueueWorker();
var app = builder.Build();

app.MapPost("/invoices/{invoiceId:int}", async (int invoiceId, IJobDispatcher dispatcher) =>
{
    await dispatcher.DispatchAsync(new SyncInvoice { InvoiceId = invoiceId });
    return Results.Accepted();
});

app.Run();

public sealed class SyncInvoice : Job, IHasJobMiddleware
{
    public int InvoiceId { get; set; }

    public IEnumerable<IJobMiddleware> Middleware(JobContext context) => new IJobMiddleware[]
    {
        new RateLimited("billing-api", maxAttempts: 60, window: TimeSpan.FromMinutes(1)),   // before WithoutOverlapping: a job the limiter holds back never took the lock
        new WithoutOverlapping($"invoice:{InvoiceId}")
    };

    public override Task HandleAsync(JobContext context, CancellationToken cancellationToken) =>
        Task.CompletedTask;                                                                 // your work goes here
}
```

Expected result: `POST /invoices/7` queues the job, and the worker runs it through the rate limiter and overlap lock. The registrations and middleware are exercised by `The_quickstart_job_runs_through_its_middleware_on_the_memory_worker` in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Queue.Coordination.Tests/DocsExampleTests.cs).

## Tasks

### How do I avoid overlapping work?

Use `WithoutOverlapping` with a stable resource key. Place `RateLimited` first when a held-back job should not acquire the lock; the quick start shows and tests that order.

### How do I reject duplicate jobs at dispatch?

Implement `IUniqueJob` and register `AddQueueCoordination`; `A_second_dispatch_of_a_unique_job_returns_null_and_another_key_does_not` verifies the duplicate is rejected.

### How do I pause a job type after repeated exceptions?

Illustrative: `ThrottlesExceptions` counts failures for its configured window and backoff; the constructor options and validation are covered in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Queue.Coordination.Tests/DocsExampleTests.cs).

```csharp
new ThrottlesExceptions(maxExceptions: 5, window: TimeSpan.FromMinutes(2), backoff: TimeSpan.FromMinutes(1));
```

This package reads no configuration keys. `AddQueueCoordination` accepts an optional cache store name for its rate limiter.

## Testing

Use `QueueFake` to assert unique dispatch behavior without starting a worker or broker; `QueueFake_mimics_the_unique_gate_and_rejects_a_chain_with_its_own_message` runs the example. The middleware quick start uses the Memory queue and Cache.

## Limits and errors

`WithoutOverlapping` is a cooperative lease, not fencing: lease cancellation cannot stop already-running work, so a stale job can overlap a replacement unless the protected resource enforces its own fence. Workers in multiple processes need a shared Cache provider. Memcached lock operations throw `NotSupportedException`: `Memcached locks are unavailable because this provider cannot safely compare and delete lock owners.` Memcached therefore cannot back `WithoutOverlapping` or unique-job coordination; its counters are also unsupported, so it cannot back `RateLimited`. The fixed-window limiter may allow up to twice the configured limit around a window boundary.

Missing Cache registration throws `InvalidOperationException`: `Naravel.Queue.Coordination needs a Cache lock and store. Call services.AddNaravelCache(configuration) (and a provider such as AddNaravelRedisCache for coordination across processes) before starting the host.`

## Related packages

| Package | Adds |
|---|---|
| [`Naravel.Queue`](https://www.nuget.org/packages/Naravel.Queue) | Job dispatch, workers and middleware |
| [`Naravel.Cache`](https://www.nuget.org/packages/Naravel.Cache) | The lock and counter stores used by coordination |

## Learn more

- Queue coordination: [English guide](https://github.com/km-arc/Naravel/blob/main/docs/en/queue-coordination.md)
- Queue: [English guide](https://github.com/km-arc/Naravel/blob/main/docs/en/queue.md)
- [Changelog](https://github.com/km-arc/Naravel/blob/main/CHANGELOG.md) · [Source and issues](https://github.com/km-arc/Naravel) · MIT license

Part of [Naravel](https://github.com/km-arc/Naravel): Laravel's names, .NET's type system. All Naravel packages share one version.
