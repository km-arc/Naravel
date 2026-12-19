# Naravel.Cache.Redis

[![NuGet](https://img.shields.io/nuget/v/Naravel.Cache.Redis.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Cache.Redis)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Cache.Redis.svg)](https://www.nuget.org/packages/Naravel.Cache.Redis)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

Redis cache and distributed-lock providers for Naravel.Cache.

| Package | Needs | Providers |
|---|---|---|
| `Naravel.Cache.Redis` | `Naravel.Cache`, `Naravel.Redis` | Redis through the shared StackExchange.Redis connection |

## What you get

- **One cache for every instance.** Name `"Driver": "redis"` in a store, and all instances read and write the same keys.
- **Fenced distributed lock leases.** Under the configured prefix, the lease is a Redis hash with `owner` and `fence` fields at `lock:v2:{<sha256-name>}:lease`; a separate `lock:v2:{<sha256-name>}:fence` counter has no TTL. The shared hash tag keeps both keys in one Redis Cluster slot. Lua scripts acquire (including same-owner idempotent reacquisition), renew and release only for the matching owner.
- **Flush stays inside the store.** `FlushAsync` removes only the keys under the store's `Prefix`, a scope flush removes only that scope, and the keys of locks are never removed. A flush throws, removing nothing, when a primary is not connected.
- **Counters in one step.** `IncrementAsync` with a TTL sets the first expiry in the same Lua operation.
- **One connection per server.** The store and its lock borrow the connection that `Naravel.Redis` owns, and equal connection strings share one.

**Fencing limitation:** the guarantee is monotonic only while the Redis counter persists; it does not make fencing safe under failover or rollback. Lease-loss cancellation is cooperative, not a fence. A protected resource must atomically reject tokens not greater than its last accepted token. Redis replication is asynchronous, so use a database sequence or equivalent for hard monotonicity. Fence counters have no TTL; keep lock names bounded. There is no counter cleanup feature.

## Quick start

Illustrative configuration: the named store needs a reachable Redis server.

Illustrative: the C# quick start needs the same Redis server; the provider integration suite exercises the cache reads and writes.

```csharp
using Naravel.Cache.Abstractions;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelCache(builder.Configuration)
    .AddNaravelRedisCache(builder.Configuration);
var app = builder.Build();

app.MapGet("/ready", async (ICacheStore cache, CancellationToken cancellationToken) =>
{
    await cache.SetAsync("ready", "ok", TimeSpan.FromMinutes(1), cancellationToken);
    return (await cache.TryGetAsync<string>("ready", cancellationToken)).Value;
});

app.Run();
```

```json
{ "Cache": { "Default": "redis", "Stores": { "redis": { "Driver": "redis", "ConnectionString": "localhost:6379" } } } }
```

Inject `ICacheStore` as usual; it now reads and writes Redis. When other Naravel modules use the same Redis server, name a shared connection with `Connection` instead of `ConnectionString` (see `Naravel.Redis`).

Expected result: `GET /ready` writes and returns `ok`.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `Cache:Default` | `memory` | A configured store name |
| `Cache:Stores:<name>:Driver` | None | `redis` |
| `Cache:Stores:<name>:Connection` | None | A configured `Redis:Stores:<name>` name |
| `Cache:Stores:<name>:ConnectionString` | None | A StackExchange.Redis connection string; required when `Connection` is absent |
| `Cache:Stores:<name>:Database` | `-1` | Integer greater than or equal to `-1` |
| `Cache:Stores:<name>:Prefix` | Store name | Any string prefix |

`Connection` and `ConnectionString` resolution and `Database` validation are implemented in [RedisCacheServiceCollectionExtensions.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Cache.Redis/RedisCacheServiceCollectionExtensions.cs).

## Testing

Use `CacheFake` to test cache-dependent application code without Redis. The `CacheFake_records_values_for_assertions` test in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Cache.Tests/DocsExampleTests.cs) runs this pattern. The provider's live Redis behavior runs in CI's `Provider integration tests` job.

## Limits and errors

If neither Redis connection setting is supplied for the `redis` store, resolution throws `InvalidOperationException`: `Redis store 'redis' requires Connection or ConnectionString.` Redis failover can roll back the fencing counter; no claim of failover safety is made. The counter has no TTL and lock names must remain bounded.

## Related packages

| Package | Adds |
|---|---|
| [`Naravel.Cache`](https://www.nuget.org/packages/Naravel.Cache) | Named stores, tags, scopes and fenced lock leases that this provider backs |
| [`Naravel.Redis`](https://www.nuget.org/packages/Naravel.Redis) | Named, shared Redis connections that the store borrows |

## Learn more

- Cache: [English guide](https://github.com/km-arc/Naravel/blob/main/docs/en/cache.md)
- Redis: [English guide](https://github.com/km-arc/Naravel/blob/main/docs/en/redis.md)
- [Changelog](https://github.com/km-arc/Naravel/blob/main/CHANGELOG.md) · [Source and issues](https://github.com/km-arc/Naravel) · MIT license

Part of [Naravel](https://github.com/km-arc/Naravel): Laravel's names, .NET's type system. All Naravel packages share one version.
