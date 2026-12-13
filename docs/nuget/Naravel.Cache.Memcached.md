# Naravel.Cache.Memcached

[![NuGet](https://img.shields.io/nuget/v/Naravel.Cache.Memcached.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Cache.Memcached)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Cache.Memcached.svg)](https://www.nuget.org/packages/Naravel.Cache.Memcached)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

Memcached cache-store provider for Naravel.Cache. Lock acquisition, renewal and release are explicitly unsupported because the provider cannot safely compare and delete lock owners; fencing is unavailable.

| Fact | Detail |
|---|---|
| **Install** | `dotnet add package Naravel.Cache.Memcached` |
| **Targets** | .NET 10 |
| **Needs** | `Naravel.Cache`, which NuGet installs with it |
| **Client** | Aerx 3.4.4, one shared client for every Memcached store in a service-provider root |

## What you get

- **Memcached behind the same cache.** Name `"Driver": "memcached"` in a store, and the cache calls you already use read and write Memcached.
- **Values only.** `SetAsync`, `TryGetAsync`, `ExistsAsync` and `RemoveAsync` handle cached values, including numeric values written with `SetAsync`. Counter methods (`IncrementAsync` and `DecrementAsync`) throw `NotSupportedException` in 0.4.0; use Memory or Redis for counters and Cache-backed rate limiting.
- **One client for every store.** All Memcached stores share one server pool, so they must list the same servers; registration throws otherwise, and changing the list needs a restart.
- **Provider-owned wire format.** Integral values use invariant UTF-8 bytes; other values use `System.Text.Json` UTF-8 bytes. Existing entries written by 0.3.0 may not be readable; use a new key prefix or let them expire.

## Quick start

```csharp
builder.Services.AddNaravelCache(builder.Configuration).AddNaravelMemcachedCache(builder.Configuration);
```

```json
{ "Cache": { "Default": "memcached", "Stores": { "memcached": { "Driver": "memcached", "Servers": { "primary": { "Address": "localhost", "Port": "11211" } } } } } }
```

Inject `ICacheStore` as usual; it reads and writes values in Memcached. Counter operations are unsupported in this release and throw `NotSupportedException`; old native counter entries are treated as missing by reads and are not automatically deleted. Memcached cannot delete by prefix, so `FlushAsync` on a scope or on `Store()` throws `NotSupportedException` instead of clearing the cluster; invalidate a subset with tags. `MemcachedCacheStore.FlushAsync` called on the raw driver throws as well; nothing in this package clears the cluster. The lock capability is registered to fail explicitly; use `Naravel.Cache.Redis` for distributed locks.

Memcached expiry has one-second granularity. Positive TTLs below one second are raised to one second, and Naravel rounds the absolute expiry deadline up to the next whole Unix second to avoid early expiry; this can retain a value for almost one second longer than requested. A zero or negative TTL removes the key, while `ttl: null` means no expiry.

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
