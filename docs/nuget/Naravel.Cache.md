# Naravel.Cache

[![NuGet](https://img.shields.io/nuget/v/Naravel.Cache)](https://www.nuget.org/packages/Naravel.Cache)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)

Named cache stores, scopes, tags, counters, rate limiting, and renewable lock leases.

## Install

| Package | Needs | Providers |
|---|---|---|
| `Naravel.Cache` | .NET 10; `Naravel.Foundation` | Built-in Memory; optional `Naravel.Cache.Redis` and `Naravel.Cache.Memcached` |

## Quick start

`appsettings.json`:

```json
{
  "Cache": {
    "Default": "memory",
    "AppPrefix": "orders",
    "Stores": { "memory": { "Driver": "memory" } }
  }
}
```

`Program.cs`:

```csharp
using Naravel.Cache.Abstractions;
using Naravel.Cache;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelCache(builder.Configuration);
var app = builder.Build();
app.MapGet("/visits", async (ICacheStore cache, CancellationToken ct) =>
    await cache.IncrementAsync("home", 1, TimeSpan.FromHours(1), ct));
app.Run();
```

The first request returns `1`; later requests return the incremented count while the key lives. The Memory counter behavior is exercised in `The_operations_return_what_the_guide_says` in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Cache.Tests/DocsExampleTests.cs).
The HTTP wrapper is illustrative; the test calls the same store operation directly.

## Tasks

### How do I cache a value and load it only on a miss?

```csharp
var settings = await cache.RememberAsync(
    "site-settings", TimeSpan.FromMinutes(10),
    ct => settingsRepository.LoadAsync(ct), cancellationToken);
```

`Basic_operations_and_RememberAsync` verifies that the factory runs once for a cached key.

### How do I isolate entries and invalidate a tag?

```csharp
var tenant = cacheManager.Scope("tenant:t1");
await tenant.Tags("orders", "recent").SetAsync("last-order", "o1", ttl);
await tenant.Tags("orders").FlushAsync();
```

`Scopes_isolate_users_and_flushing_a_tag_invalidates_its_entries` checks the isolation and invalidation.

### How do I run work under a renewable lock?

```csharp
var ran = await cacheLock.BlockAsync(
    "process-order:1",
    ttl: TimeSpan.FromSeconds(30),
    wait: TimeSpan.FromSeconds(5),
    callback: async _ => { await Task.Yield(); });
```

`Memory_lock_runs_the_callback_and_only_the_owner_token_releases` covers the callback and owner check.

### How do I test cache use without a backend?

```csharp
using Naravel.Cache.Testing;
var fake = new CacheFake();
await fake.SetAsync("profile:42", "cached", TimeSpan.FromMinutes(10));
fake.AssertHas<string>("profile:42");
```

`CacheFake` is an in-memory `ICacheStore`; this example is exercised by `CacheFake_records_values_for_assertions` in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Cache.Tests/DocsExampleTests.cs).

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `Cache:Default` | `memory` | Name of a registered store |
| `Cache:AppPrefix` | `app` | Any string used as the application prefix |
| `Cache:MaxTaggedTtl` | 30 days | Positive duration |
| `Cache:Stores:<name>:Driver` | No per-store default | `memory`, or a driver from an installed provider |

Provider-specific settings belong under that store's section. Configure values before startup; adding a new named store requires registering its provider.

## Testing

Use `Naravel.Cache.Testing.CacheFake` where `ICacheStore` is expected. It follows the Memory store's value and expiry behavior, exposes recorded `Keys`, and provides `AssertHas`, `AssertMissing`, `AssertEmpty` and `Reset`.

## Limits and errors

- A cache lease is cooperative, not a guarantee that an expired holder's work stops. Memory fencing is monotonic only within its process. Redis `requireFencing: true` means `MonotonicWhileCounterPersists`; it does not mean safe under failover or rollback. The protected resource must atomically reject tokens not greater than the last accepted token.
- `FencingGuarantee` is `MonotonicWithinProcess` for Memory, `MonotonicWhileCounterPersists` for Redis, and `None` for Memcached; `SupportsFencing` remains true exactly when the guarantee is not `None`. Redis counters have no TTL, so use bounded, stable lock names. Redis lock scripts use a shared hash tag for their lease and counter keys. See [RedisLock.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Cache.Redis/RedisLock.cs) and [Redis lock capability tests](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Cache.Tests/RedisLockCapabilityServerTests.cs).
- Reacquiring a live lease with the same `ownerToken` is idempotent only while the lease is live and keeps its token; after expiry it receives a higher token. A stale release returns `false`. `CancellationToken` is cooperative cancellation, not a fence, and cannot stop a write already in progress.
- For hard monotonicity across Redis failover, use a database sequence or equivalent. The protected resource must atomically reject stale writes; for example, illustrative SQL (the resource schema is application-specific):

```sql
UPDATE items SET value = @value, fence = @t
WHERE id = @id AND fence < @t;
```
- Memcached counters are unsupported: Aerx cannot guarantee atomic TTL-bounded counter creation. The exact error is `The Memcached cache store 'memcached' does not support counter operations because Aerx cannot guarantee atomic TTL-bounded counter creation. Use a Memory or Redis store.`
- Memcached expires values at whole-second granularity. `SetAsync` adds a one-second safety margin, so values may remain for almost two seconds longer than requested. Lock operations throw `NotSupportedException`: `Memcached locks are unavailable because this provider cannot safely compare and delete lock owners.` With `requireFencing: true`, acquisition throws `NotSupportedException`: `Memcached locks do not support fencing.`

Memcached counter and lock errors are implemented in [MemcachedCacheStore.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Cache.Memcached/MemcachedCacheStore.cs) and [MemcachedLock.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Cache.Memcached/MemcachedLock.cs); TTL handling is in that store. The tests are in [MemcachedProviderTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Cache.Tests/MemcachedProviderTests.cs).

## Related packages

- [Naravel.Cache.Redis](https://github.com/km-arc/Naravel/blob/main/docs/nuget/Naravel.Cache.Redis.md) and [Naravel.Cache.Memcached](https://github.com/km-arc/Naravel/blob/main/docs/nuget/Naravel.Cache.Memcached.md)
- [Naravel.Routing.Cache](https://github.com/km-arc/Naravel/blob/main/docs/nuget/Naravel.Routing.Cache.md)
- [Cache guide](https://github.com/km-arc/Naravel/blob/main/docs/en/cache.md)
