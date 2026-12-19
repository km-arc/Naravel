# Naravel.Routing.Cache

[![NuGet](https://img.shields.io/nuget/v/Naravel.Routing.Cache.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Routing.Cache)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Routing.Cache.svg)](https://www.nuget.org/packages/Naravel.Routing.Cache)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

A shared store for the Naravel.Routing throttle middleware, counting in a Naravel.Cache store (for example Redis) so every application instance uses one quota.

| Package | Needs | Providers |
|---|---|---|
| `dotnet add package Naravel.Routing.Cache` | `Naravel.Routing`, `Naravel.Cache`, ASP.NET Core shared framework | Any supported Cache store; Redis shares quotas across processes |

## What you get

- **One quota for every instance.** The `throttle` middleware of Naravel.Routing counts in a Naravel.Cache store instead of in the process.
- **Nothing else changes.** Policies and `throttle:login` stay as they are.
- **Shared only if the store is.** A Redis store is shared between instances; a Memory store is still per process. Memcached does not support cache counters in 0.4.0.
- **The problem it solves.** Without it each process counts alone, so N instances allow N times the limit.

## Quick start

Illustrative: the configured Redis store needs a reachable server. The docs example test uses Memory and a fake clock; Redis integration tests run in CI.

```json
{
  "Cache": {
    "Stores": {
      "shared": { "Driver": "redis", "ConnectionString": "localhost:6379", "Prefix": "myapp" }
    }
  }
}
```

```csharp
using Naravel.Routing;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelCache(builder.Configuration)
    .AddNaravelRedisCache(builder.Configuration);
builder.Services.AddNaravelRouting(o =>
    o.ConfigureThrottlePolicy("login", 5, TimeSpan.FromMinutes(1)));
builder.Services.AddNaravelSharedThrottle("shared");
var app = builder.Build();

app.MapPost("/login", () => Results.Ok()).Middleware("throttle:login");
app.Run();
```

Expected result: with Redis available, the quota for `throttle:login` is shared by every instance using the `shared` store; the sixth request in the configured minute is rejected.

## Configuration

This package reads no JSON keys of its own. Configure the selected store under `Cache:Stores`; those keys and defaults belong to [`Naravel.Cache`](https://github.com/km-arc/Naravel/blob/main/docs/nuget/Naravel.Cache.md). `AddNaravelSharedThrottle` takes the store name as an argument.

## Testing

The in-memory example uses `ManualClock` and a Memory Cache store. `The_guides_policies_count_in_the_named_store_and_keep_their_headers` in [SharedThrottleDocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Routing.Cache.Tests/SharedThrottleDocsExampleTests.cs) verifies the quota and response headers.

## Limits and errors

The selected store must support cache counters. Memory is process-local; Redis provides a shared counter. Memcached counters throw `NotSupportedException`: `The Memcached cache store 'memcached' does not support counter operations because Aerx cannot guarantee atomic TTL-bounded counter creation. Use a Memory or Redis store.` Use Redis or Memory, not Memcached, for this middleware.

## Learn more

- Routing: [English guide](https://github.com/km-arc/Naravel/blob/main/docs/en/routing.md)
- Cache: [English guide](https://github.com/km-arc/Naravel/blob/main/docs/en/cache.md)
- [Changelog](https://github.com/km-arc/Naravel/blob/main/CHANGELOG.md) · [Source and issues](https://github.com/km-arc/Naravel) · MIT license

## Related packages

| Package | Adds |
|---|---|
| [`Naravel.Routing`](https://www.nuget.org/packages/Naravel.Routing) | Route middleware and throttle policies |
| [`Naravel.Cache`](https://www.nuget.org/packages/Naravel.Cache) | The named store used for shared counts |

Part of [Naravel](https://github.com/km-arc/Naravel): Laravel's names, .NET's type system. All Naravel packages share one version.
