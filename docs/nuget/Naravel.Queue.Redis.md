# Naravel.Queue.Redis

[![NuGet](https://img.shields.io/nuget/v/Naravel.Queue.Redis.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Queue.Redis)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Queue.Redis.svg)](https://www.nuget.org/packages/Naravel.Queue.Redis)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

Redis queue driver for Naravel.Queue, built on StackExchange.Redis - priority buckets, delayed jobs and automatic reclaim of jobs left behind by a crashed worker.

| Fact | Detail |
|---|---|
| **Install** | `dotnet add package Naravel.Queue.Redis` |
| **Targets** | .NET 10 |
| **Needs** | `Naravel.Queue` and `Naravel.Redis`, which NuGet installs with it |
| **Driver** | `redis`, added with `AddRedisDriver` |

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
using Naravel.Queue.Redis;

builder.Services.AddQueue(builder.Configuration).AddRedisDriver(builder.Configuration);   // also registers Naravel.Redis
builder.Services.AddQueueWorker();
```

A store needs a `ConnectionString`, or a `Connection` that names a Naravel.Redis store whose connection the driver then reuses. `VisibilityTimeoutSeconds` (default 300) is how long a job may stay reserved by a worker that has disappeared before it goes back to the queue, so set it above your longest job. It must be greater than zero: a store with zero, a negative number or NaN throws an `InvalidOperationException` that names the store, when the store is first resolved and before a connection is opened, and `new RedisQueueDriver(connection, timeout)` throws `ArgumentOutOfRangeException` for the same values. `SizeAsync` checks its token before each request, so a cancelled caller gets an `OperationCanceledException` without a round trip; a request already sent is not interrupted. Failed jobs are kept in memory unless you add `builder.Services.AddRedisFailedJobStore()`, which keeps them in a Redis hash (`netqueue:failed-jobs` unless you pass another key).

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
