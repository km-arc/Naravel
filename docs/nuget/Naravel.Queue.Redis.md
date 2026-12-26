# Naravel.Queue.Redis

[![NuGet](https://img.shields.io/nuget/v/Naravel.Queue.Redis.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Queue.Redis)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Queue.Redis.svg)](https://www.nuget.org/packages/Naravel.Queue.Redis)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

Redis queue driver for Naravel.Queue, built on StackExchange.Redis - priority buckets, delayed jobs and automatic reclaim of jobs left behind by a crashed worker.

| Package | Needs | Providers |
|---|---|---|
| `dotnet add package Naravel.Queue.Redis` | `Naravel.Queue`, `Naravel.Redis` | Redis through the shared StackExchange.Redis connection |

## What you get

- **Ten priority buckets.** Each queue keeps one ready list per priority, 0 to 9, and 9 comes out first.
- **Cancellation is a check before each command.** StackExchange.Redis takes no token: a cancelled token stops a call before a command is sent, and a command that was already sent is awaited so you learn its outcome. A queue state change is one Lua script (all or nothing).
- **Delays and recovery in one pop.** Each pop promotes the delayed jobs that are due and reclaims reserved jobs whose visibility timeout expired.
- **Fenced reservations.** A worker that outlives its visibility timeout cannot acknowledge the copy that another worker now owns; the job simply runs a second time.
- **No hidden failed list.** A job that exhausted its attempts is removed from the queue and recorded by the failed-job store; the driver keeps no copy of its own. Use `AddRedisFailedJobStore()` or the database store to keep failed jobs across restarts.
- **One connection with the rest of Naravel.** `Connection` names a `Naravel.Redis` store, so the queue and the cache can share one connection.
- **Batches that outlive the process.** `AddRedisBatchRepository()` keeps batch state in Redis; the default tracking is in memory.
- **Batch history you can prune.** `RedisBatchRepository` implements `IPrunableBatchRepository`: `PruneFinishedAsync` deletes the batches that are finished and whose callbacks were all delivered, and never a running batch or one with undelivered callbacks.

## Redis Cluster compatibility

Redis Cluster is not supported by this package. The following Lua scripts pass multiple Redis keys in one script:

| Script | Keys passed | Source |
|---|---:|---|
| `PushScript` | 3 | [`RedisQueueDriver.cs`: definition at 100, call at 210](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Queue.Redis/RedisQueueDriver.cs#L100) |
| `PopScript` | 13 | [`RedisQueueDriver.cs`: definition at 110, call at 223](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Queue.Redis/RedisQueueDriver.cs#L110) |
| `AckScript` | 2 | [`RedisQueueDriver.cs`: definition at 159, call at 243](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Queue.Redis/RedisQueueDriver.cs#L159) |
| `ReleaseScript` | 4 | [`RedisQueueDriver.cs`: definition at 171, call at 263](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Queue.Redis/RedisQueueDriver.cs#L171) |
| `FailScript` | 2 | [`RedisQueueDriver.cs`: definition at 188, call at 279](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Queue.Redis/RedisQueueDriver.cs#L188) |
| `RegisterScript` | 2 | [`RedisBatchRepository.cs`: definition at 47, call at 175](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Queue.Redis/RedisBatchRepository.cs#L47) |
| `RegisterDispatchScript` | 2 | [`RedisBatchRepository.cs`: definition at 65, call at 235](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Queue.Redis/RedisBatchRepository.cs#L65) |

These scripts use keys built without a shared Redis Cluster hash tag. Their keys can fall in different hash slots, causing `CROSSSLOT`; Naravel.Queue.Redis does not currently add hash tags to co-locate them.

## Quick start

Illustrative: this configuration needs a reachable Redis server. The live provider suite is service-gated locally and runs in CI's `Provider integration tests` job.

```json
{
  "NaravelQueue": {
    "Default": "redis",
    "Stores": {
      "redis": { "Driver": "redis", "ConnectionString": "localhost:6379", "VisibilityTimeoutSeconds": "300" }
    }
  }
}
```

```csharp
using Naravel.Queue.Extensions;
using Naravel.Queue.Dispatch;
using Naravel.Queue.Jobs;
using Naravel.Queue.Redis;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddQueue(builder.Configuration).AddRedisDriver(builder.Configuration);   // also registers Naravel.Redis
builder.Services.AddJob<SendWelcomeEmail>("mail.welcome");
builder.Services.AddQueueWorker();
var app = builder.Build();

app.MapPost("/welcome", async (IJobDispatcher dispatcher) =>
{
    await dispatcher.DispatchAsync(new SendWelcomeEmail());
    return Results.Accepted();
});

app.Run();

public sealed class SendWelcomeEmail : Job
{
    public override Task HandleAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}
```

Expected result: `POST /welcome` stores a job in the `redis` queue for the worker; reservations that expire are reclaimed.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `NaravelQueue:Default` | Empty; configure a store name | A configured queue store |
| `NaravelQueue:Stores:<name>:Driver` | None | `redis` |
| `NaravelQueue:Stores:<name>:Connection` | None | A configured `Redis:Stores:<name>` name |
| `NaravelQueue:Stores:<name>:ConnectionString` | None | StackExchange.Redis connection string; required when `Connection` is absent |
| `NaravelQueue:Stores:<name>:VisibilityTimeoutSeconds` | `300` | Positive number of seconds |

`AddRedisDriver` reads these values in [RedisQueueDriver.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Queue.Redis/RedisQueueDriver.cs).

## Testing

Use `QueueFake` for application dispatch assertions without Redis; the `QueueFake_assertions_fail_with_the_messages_in_the_guide` test in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Queue.Tests/DocsExampleTests.cs) runs the in-memory pattern. Redis driver integration tests run in CI's `Provider integration tests` job.

## Limits and errors

`VisibilityTimeoutSeconds` must be positive. Direct construction throws `ArgumentOutOfRangeException`: `The visibility timeout must be greater than zero.` An invalid configured value throws `InvalidOperationException` before opening a connection. Failed jobs stay in memory unless you register `AddRedisFailedJobStore`.

Redis Cluster is not supported: the multi-key Lua scripts use keys without a shared hash tag and can fail with `CROSSSLOT`. Reservation IDs fence ack, release and failure operations for the current queue reservation; they do not make Redis failover safe.

The batch repository and failed-job store read whole hashes ([batch read at line 282](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Queue.Redis/RedisBatchRepository.cs#L282), [failed-job read at line 49](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Queue.Redis/RedisFailedJobStore.cs#L49)); StackExchange.Redis's default `MaxReplySize` is 2 GiB, and a larger reply fails the connection with a protocol error ([default source](https://github.com/StackExchange/StackExchange.Redis/blob/3.6.0/src/StackExchange.Redis/Configuration/DefaultOptionsProvider.cs)).

## Related packages

| Package | Adds |
|---|---|
| [`Naravel.Queue`](https://www.nuget.org/packages/Naravel.Queue) | Jobs, retries with backoff, chaining, batching and the background worker |
| [`Naravel.Redis`](https://www.nuget.org/packages/Naravel.Redis) | Named, shared Redis connections that the driver can borrow |

## Learn more

- Queue: [English guide](https://github.com/km-arc/Naravel/blob/main/docs/en/queue.md)
- Redis: [English guide](https://github.com/km-arc/Naravel/blob/main/docs/en/redis.md)
- [Changelog](https://github.com/km-arc/Naravel/blob/main/CHANGELOG.md) · [Source and issues](https://github.com/km-arc/Naravel) · MIT license

Part of [Naravel](https://github.com/km-arc/Naravel): Laravel's names, .NET's type system. All Naravel packages share one version.
