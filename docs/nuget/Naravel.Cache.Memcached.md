# Naravel.Cache.Memcached

[![NuGet](https://img.shields.io/nuget/v/Naravel.Cache.Memcached.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Cache.Memcached)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Cache.Memcached.svg)](https://www.nuget.org/packages/Naravel.Cache.Memcached)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

Memcached cache-store provider for Naravel.Cache. Lock acquisition, renewal and release are explicitly unsupported because the provider cannot safely compare and delete lock owners; fencing is unavailable.

| Package | Needs | Providers |
|---|---|---|
| `Naravel.Cache.Memcached` | `Naravel.Cache` | Memcached through Aerx; one client is shared for stores with the same server topology |

## What you get

- **Memcached behind the same cache.** Name `"Driver": "memcached"` in a store, and the cache calls you already use read and write Memcached.
- **Values only.** `SetAsync`, `TryGetAsync`, `ExistsAsync` and `RemoveAsync` handle cached values, including numeric values written with `SetAsync`. Counter methods (`IncrementAsync` and `DecrementAsync`) throw `NotSupportedException` under MCD-003 because Aerx cannot guarantee atomic Add-only, TTL-bounded counter creation. `CacheRateLimiter` and `Naravel.Routing.Cache` shared throttling also require counters; use Memory or Redis.
- **One client for every store.** All Memcached stores share one server pool, so they must list the same servers; registration throws otherwise, and changing the list needs a restart.
- **Provider-owned wire format.** Integral values use invariant UTF-8 bytes; other values use `System.Text.Json` UTF-8 bytes. Existing entries written by 0.3.0 may not be readable; use a new key prefix or let them expire.

## Quick start

Illustrative: both snippets need a reachable Memcached server. The values-only behavior is covered by the provider integration suite.

```csharp
using Naravel.Cache.Abstractions;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelCache(builder.Configuration)
    .AddNaravelMemcachedCache(builder.Configuration);
var app = builder.Build();

app.MapGet("/ready", async (ICacheStore cache, CancellationToken cancellationToken) =>
{
    await cache.SetAsync("ready", "ok", TimeSpan.FromMinutes(1), cancellationToken);
    return (await cache.TryGetAsync<string>("ready", cancellationToken)).Value;
});

app.Run();
```

```json
{ "Cache": { "Default": "memcached", "Stores": { "memcached": { "Driver": "memcached", "Servers": { "primary": { "Address": "localhost", "Port": "11211" } } } } } }
```

Expected result: `GET /ready` writes and returns `ok`.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `Cache:Default` | `memory` | A configured store name |
| `Cache:Stores:<name>:Driver` | None | `memcached` |
| `Cache:Stores:<name>:Prefix` | Store name | Any string prefix |
| `Cache:Stores:<name>:Servers:<server>:Address` | `127.0.0.1` | A Memcached server address |
| `Cache:Stores:<name>:Servers:<server>:Port` | `11211` | Integer from 1 through 65535 |
| `Cache:Stores:<name>:Username` / `Password` | Unset | Credentials accepted by the configured server |

`AddNaravelMemcachedCache` reads these store settings in [MemcachedCacheServiceCollectionExtensions.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Cache.Memcached/MemcachedCacheServiceCollectionExtensions.cs).

## Testing

Use the in-memory `CacheFake` for application tests that depend on `ICacheStore`; the `CacheFake_records_values_for_assertions` test in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Cache.Tests/DocsExampleTests.cs) runs the example. Live Memcached tests are service-gated in CI's `Provider integration tests` job.

## Limits and errors

Inject `ICacheStore` as usual; it reads and writes values in Memcached. Counter operations are unsupported and throw `NotSupportedException`: `The Memcached cache store 'memcached' does not support counter operations because Aerx cannot guarantee atomic TTL-bounded counter creation. Use a Memory or Redis store.` Lock acquisition, renewal and release also throw `NotSupportedException`: `Memcached locks are unavailable because this provider cannot safely compare and delete lock owners.` The provider has no fencing capability and cannot back unique-job coordination or queue reservations that require locks. Use `Naravel.Cache.Redis` for distributed locks.

Memcached expiry has whole-second granularity. For `SetAsync`, Naravel adds a one-second safety margin, using rounded-up relative expiry below the 30-day protocol boundary and a rounded-up absolute Unix deadline at or above it. This avoids early expiry at the server's second boundary and can retain a value for up to almost two seconds longer than requested. If the adjusted absolute deadline exceeds Memcached's 32-bit expiry range, `SetAsync` throws `ArgumentOutOfRangeException` with `The Memcached expiry protocol cannot represent this absolute deadline.` rather than wrapping; `TimeSpan.MaxValue` remains the no-expiry sentinel. A zero or negative TTL removes the key, while `ttl: null` means no expiry. This TTL handling does not change the shared `ICacheStore` contract and does not apply to counters.

This provider registers Naravel's `ICacheStore` only; it does not register `IDistributedCache`. Applications that directly depended on the old transitive Enyim package must add their own dependency or migrate to Aerx.

## Related packages

| Package | Adds |
|---|---|
| [`Naravel.Cache`](https://www.nuget.org/packages/Naravel.Cache) | Named stores, tags, scopes and the cache abstractions |
| [`Naravel.Cache.Redis`](https://www.nuget.org/packages/Naravel.Cache.Redis) | The Redis provider: fenced lock leases, and a flush that stays inside the store's prefix |

## Learn more

- Cache: [English guide](https://github.com/km-arc/Naravel/blob/main/docs/en/cache.md)
- [Changelog](https://github.com/km-arc/Naravel/blob/main/CHANGELOG.md) · [Source and issues](https://github.com/km-arc/Naravel) · MIT license

Part of [Naravel](https://github.com/km-arc/Naravel): Laravel's names, .NET's type system. All Naravel packages share one version.
