# Naravel.Redis

[![NuGet](https://img.shields.io/nuget/v/Naravel.Redis.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Redis)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Redis.svg)](https://www.nuget.org/packages/Naravel.Redis)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

Named, shared Redis connections for Naravel modules: one StackExchange.Redis multiplexer per name, owned and disposed by one manager.

| Package | Needs | Providers |
|---|---|---|
| `Naravel.Redis` | `Naravel.Foundation` | StackExchange.Redis; Cache.Redis and Queue.Redis borrow the named connections |

## What you get

- **Named connections.** Each store under `Redis:Stores:<name>` is a `ConnectionString`; `Connection()` returns a lazy handle for the default and `Connection("name")` another.
- **The real StackExchange.Redis.** `await connection.GetMultiplexerAsync(ct)` returns the `IConnectionMultiplexer`; commands are never wrapped.
- **One owner.** One multiplexer per name, owned and disposed by one manager.
- **Async initialization.** Configured stores warm at host startup by default. `ConnectOnStartup: false` defers connection until first async use; `FailFastOnStartup: true` makes warm-up failures fail host startup.
- **Credential handling.** Configured connection strings are read from `IOptionsMonitor` when opening. `FromConnectionString` retains parsed options, not the raw input string instance. The multiplexer and configuration providers still hold credentials in process memory.

## Quick start

Illustrative: the endpoint needs a reachable Redis server; the default connection and opener seam are tested without Redis in `DocsExampleTests`.

```json
{ "Redis": { "Default": "main", "Stores": { "main": { "ConnectionString": "localhost:6379" } } } }
```

```csharp
using Naravel.Redis;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelRedis(builder.Configuration);
var app = builder.Build();

app.MapPost("/visits", async (RedisManager redis) =>
{
    var multiplexer = await redis.Connection().GetMultiplexerAsync();
    var db = multiplexer.GetDatabase();   // the real StackExchange.Redis IDatabase
    return Results.Ok(new { count = await db.StringIncrementAsync("visits") });
});

app.Run();
```

Expected result: each `POST /visits` returns the next Redis-backed count.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `Redis:Default` | Empty; configure a store name | A configured store name |
| `Redis:Stores:<name>:ConnectionString` | None | A StackExchange.Redis connection string |
| `Redis:ConnectOnStartup` | `true` | `true` or `false` |
| `Redis:FailFastOnStartup` | `false` | `true` or `false`; applies to startup warm-up |

These are the only Naravel.Redis settings; StackExchange.Redis connection options belong in its connection string. See [RedisOptions.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Redis/RedisOptions.cs) and [RedisServiceCollectionExtensions.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Redis/RedisServiceCollectionExtensions.cs).

## Tasks

### How do I add a second named connection?

Illustrative configuration; the named connection and runtime extension behavior are exercised by `The_complete_example_opens_its_second_connection_with_its_own_string_and_extends_at_run_time`.

```json
{ "Redis": { "Default": "main", "Stores": { "main": { "ConnectionString": "localhost:6379" }, "sessions": { "ConnectionString": "localhost:6379,defaultDatabase=2" } } } }
```

```csharp
var sessions = redis.Connection("sessions");
var multiplexer = await sessions.GetMultiplexerAsync(cancellationToken);
```

### How do I share a connection with Cache or Queue?

Configure their store with `"Connection": "main"` and register the matching provider. Both providers borrow the manager-owned multiplexer; they do not dispose it.

### How do I defer connection until first async use?

Set `Redis:ConnectOnStartup` to `false`. The handle remains lazy and the first async operation opens the configured connection.

## Testing

Register a `Func<ConfigurationOptions, Task<IConnectionMultiplexer>>` opener before `AddNaravelRedis` to return a stand-in and verify names, opening, and disposal without a Redis server. The examples are exercised by [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Redis.Tests/DocsExampleTests.cs).

## Limits and errors

A configured store named `bad` without `ConnectionString` throws `InvalidOperationException`: `Redis connection 'bad' requires ConnectionString.` Connection failures are StackExchange.Redis exceptions and are retried on a later async use; this package does not provide Redis Cluster or Sentinel policy beyond what the connection string supports.

## Related packages

| Package | Adds |
|---|---|
| [`Naravel.Cache.Redis`](https://www.nuget.org/packages/Naravel.Cache.Redis) | Redis-backed Cache stores and locks |
| [`Naravel.Queue.Redis`](https://www.nuget.org/packages/Naravel.Queue.Redis) | Redis-backed queues |

## Learn more

- Redis: [English guide](https://github.com/km-arc/Naravel/blob/main/docs/en/redis.md)
- [Changelog](https://github.com/km-arc/Naravel/blob/main/CHANGELOG.md) · [Source and issues](https://github.com/km-arc/Naravel) · MIT license

Part of [Naravel](https://github.com/km-arc/Naravel): Laravel's names, .NET's type system. All Naravel packages share one version.
