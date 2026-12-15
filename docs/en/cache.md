# Cache

`Naravel.Cache` provides named cache stores, per-user/tenant scoping, tag-version invalidation and token-owned locks. It builds on `Naravel.Foundation`; Redis and Memcached providers are opt-in packages.

## Quickstart

Add the package, register it and inject `ICacheStore`. With no configuration at all you get an in-memory store, which is enough to try everything on this page.

```sh
dotnet add package Naravel.Cache
```

```csharp
using Naravel.Cache;
using Naravel.Cache.Abstractions;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelCache(builder.Configuration);

var app = builder.Build();

app.MapGet("/time", (ICacheStore cache) =>
    cache.RememberAsync("server-time", TimeSpan.FromSeconds(30),
        () => Task.FromResult(DateTime.UtcNow.ToString("T"))));

app.Run();
```

Reload `/time`: the value stays the same for 30 seconds, then the factory runs again.

To share one cache between several instances of the application, add the Redis provider and make it the default store (`"Default": "redis"` in the [configuration](#configuration)):

```csharp
builder.Services.AddNaravelCache(builder.Configuration).AddNaravelRedisCache(builder.Configuration);
builder.Services.AddNaravelRateLimiter("redis");   // optional: the login throttle further down, counted in that store
```

## Register providers

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services
    .AddNaravelCache(builder.Configuration)
    .AddNaravelRedisCache(builder.Configuration)
    .AddNaravelMemcachedCache(builder.Configuration);

var app = builder.Build();
app.Run();
```

Register the core package before backend providers. Add only providers used by the application. `AddNaravelCache` binds the `Cache` section by default; pass a section name as the second argument to use another section.

## Configuration

```json
{
  "Cache": {
    "Default": "memory",
    "AppPrefix": "orders-api",
    "Stores": {
      "memory": {
        "Driver": "memory",
        "Prefix": "orders-api:memory"
      },
      "redis": {
        "Driver": "redis",
        "ConnectionString": "localhost:6379",
        "Database": "0",
        "Prefix": "orders-api:redis"
      },
      "memcached": {
        "Driver": "memcached",
        "Prefix": "orders-api:memcached",
        "Servers": {
          "primary": { "Address": "localhost", "Port": "11211" }
        }
      }
    }
  }
}
```

Use environment variables or a secret provider for credentials. Store names are case-insensitive. `Default` defaults to `memory`; `AppPrefix` defaults to `app`. A provider registers the configured store names at startup. Changes to values in an existing store are reloaded by Foundation; adding a new store after startup requires registering/restarting the host.

The `Prefix` is applied to raw keys before they reach the backend. Redis flush is restricted to that prefix and leaves the v2 lock keys (`<Prefix>:lock:v2:{<sha256-name>}:lease` and the matching `:fence` counter) alone. Memcached has no prefix-scoped delete operation; see limitations below.

Named Memory stores use their store name as the default prefix when `Prefix` is omitted, so they remain isolated despite sharing the process memory cache. For connection-pool efficiency, all configured Memcached stores use one client and must declare the same server list. Changing that server list requires a host restart; other store settings continue to follow Foundation's reload behavior.

## Basic operations

Inject `ICacheStore` for the default application-scoped store. This service is a `ScopedCacheStore` view over the manager-owned default driver, not the driver instance itself; `CacheManager` owns and disposes the underlying driver. Direct `ICacheLock` injection resolves the actual default lock driver through Foundation's ownership-aware registration, so DI disposes that instance and `LockManager` skips it:

```csharp
using Naravel.Cache.Abstractions;

public sealed class SettingsService(ICacheStore cache)
{
    public Task SetAsync(string key, string value, CancellationToken cancellationToken) =>
        cache.SetAsync(key, value, TimeSpan.FromMinutes(10), cancellationToken);

    public async Task<string?> GetAsync(string key, CancellationToken cancellationToken)
    {
        var (found, value) = await cache.TryGetAsync<string>(key, cancellationToken);
        return found ? value : null;
    }
}
```

`RememberAsync` loads on a miss and stores the result:

```csharp
var settings = await cache.RememberAsync(
    "site-settings",
    TimeSpan.FromMinutes(10),
    ct => settingsRepository.LoadAsync(ct),
    cancellationToken);
```

Every operation, and what it returns:

| Method | Returns | What it does |
|---|---|---|
| `TryGetAsync<T>(key, ct)` | `(bool Found, T? Value)` | Reads a value. `Found` tells a missing key apart from a stored `default`. |
| `SetAsync<T>(key, value, ttl, ct)` | `Task` | Stores a value. `ttl: null` means no expiry. A `ttl` of zero or less means the value is already expired: nothing is stored and any value under the key is removed. |
| `ExistsAsync(key, ct)` | `bool` | Whether a live value is stored. |
| `RemoveAsync(key, ct)` | `bool` | Deletes a key; `true` when it existed. |
| `PullAsync<T>(key, ct)` | `T?` | Reads and deletes in one call; `default` when the key is missing. |
| `RememberAsync<T>(key, ttl, factory, ct)` | `T` | Returns the stored value, or runs `factory`, stores its result and returns it. |
| `RememberForeverAsync<T>(key, factory, ct)` | `T` | The same, with no expiry. |
| `IncrementAsync(key, by, ct)` and `IncrementAsync(key, by, ttl, ct)` | `long` | Adds `by` to a counter and returns the new value on Memory and Redis. The `ttl` overload sets the expiry only when it creates the key. Memcached throws `NotSupportedException` under MCD-003 because Aerx cannot guarantee atomic TTL-bounded counter creation. |
| `DecrementAsync(key, by, ct)` | `long` | Subtracts `by` and returns the new value on Memory and Redis. Memcached throws `NotSupportedException` under MCD-003 for the same counter-creation limitation. |
| `FlushAsync(ct)` | `Task` | Removes the keys of this view: everything under the application prefix on `Store()`, and only that scope and the scopes nested under it on `ForUser(...)` and `Scope(...)`. See [Flushing a scope](#flushing-a-scope) and [limitations](#provider-behavior-and-limitations). |

`PullAsync`, `RememberAsync` and `RememberForeverAsync` are extension methods in the `Naravel.Cache` namespace, so add `using Naravel.Cache;` next to `using Naravel.Cache.Abstractions;`. `RememberAsync` takes a factory with or without a `CancellationToken`: `() => ...` or `ct => ...`.

```csharp
await cache.SetAsync("greeting", "hello", TimeSpan.FromMinutes(10), ct);

var (found, value) = await cache.TryGetAsync<string>("greeting", ct);   // found == true, value == "hello"
var removed = await cache.RemoveAsync("greeting", ct);                  // true: it existed
var removedAgain = await cache.RemoveAsync("greeting", ct);             // false: it is gone

var visits = await cache.IncrementAsync("visits:home", 1, TimeSpan.FromHours(1), ct);   // 1, then 2, then 3 ...
var stock = await cache.IncrementAsync("stock:42", 10, ct);                              // 10
stock = await cache.DecrementAsync("stock:42", 3, ct);                                   // 7

var rates = await cache.RememberForeverAsync("exchange-rates", () => LoadRatesAsync(ct), ct);   // loaded once; LoadRatesAsync stands for your own method

await cache.SetAsync("flash:message", "saved", TimeSpan.FromMinutes(1), ct);
var message = await cache.PullAsync<string>("flash:message", ct);       // "saved"; the key is now gone
```

Three things to know before you rely on these:

- **`RememberAsync` does not lock.** If two requests miss the same key at the same moment, both run the factory and the last write wins. For an expensive or side-effecting factory, wrap the call in a [lock](#locks).
- **Memcached is value-only in 0.4.0.** It supports `SetAsync` and reads of numeric values, but its counter methods throw `NotSupportedException` under MCD-003: Aerx cannot guarantee atomic Add-only, TTL-bounded counter creation. This also means `CacheRateLimiter` and `Naravel.Routing.Cache` shared throttling cannot use a Memcached store; use Memory or Redis.
- **Counters that should expire need the `ttl` overload.** On the Memory store the plain `IncrementAsync(key, by, ct)` keeps the counter with no expiry.
- **A TTL of zero or less removes the key; only `null` means no expiry.** `SetAsync` with such a TTL stores nothing and removes the value that was under the key, in every store and in `CacheFake`, so a lifetime worked out as "time until a deadline" ends in "not cached" once the deadline has passed. A configured TTL of zero switches caching off for that key without an error, so check configured values where you read them. The `IncrementAsync` overload with a `ttl` is different: it still throws for a `ttl` of zero or less.


## Select a store

Use `CacheManager` when choosing a store at runtime:

```csharp
using Naravel.Cache;

public sealed class ReportCache(CacheManager cache)
{
    public ICacheStore RedisStore() => cache.Store("redis");
}
```

The manager inherits Foundation's runtime `Extend`, config reload, store caching, case-insensitive names and disposal behavior. Factories should return instances the manager may own and dispose.

A custom cache store can be registered after startup:

```csharp
cacheManager.Extend("custom", _ => new MyCacheStore("custom"));
var custom = cacheManager.Store("custom");
```

A custom store that supports locks must be registered separately with `LockManager.Extend`; the cache and lock contracts are intentionally independent.

A store registered with an asynchronous factory (a custom store that must connect before first use) cannot be created by `Store()`, which is synchronous. Create it once with `DriverAsync`, for example at startup; after that `Store` returns it:

```csharp
cacheManager.Extend("remote", async (sp, ct) =>
{
    var store = new MyRemoteCacheStore("remote");
    await store.ConnectAsync(ct);
    return store;
});

await cacheManager.DriverAsync("remote", cancellationToken);   // creates and caches the store
var remote = cacheManager.Store("remote");                     // now works; before DriverAsync it throws
```

Calling `Store("remote")` before `DriverAsync` throws `InvalidOperationException`: `Driver 'remote' is registered with an asynchronous factory and has not been created yet. Use DriverAsync to create it.` `DriverAsync` returns the raw store, without the application prefix; use `Store`, `ForUser` or `Scope` for the view your code should read and write. The built-in Memory, Redis and Memcached stores are synchronous, so they need none of this.

## Scopes and tags

Scope keys explicitly to a user or tenant; no ambient HTTP identity is read:

```csharp
var userCache = cacheManager.ForUser(userId);
await userCache.SetAsync("cart-count", 3, TimeSpan.FromMinutes(5), cancellationToken);

var tenantCache = cacheManager.Scope($"tenant:{tenantId}");
await tenantCache.Tags("orders", "recent").SetAsync("last-order", order, ttl, cancellationToken);
await tenantCache.Tags("orders").FlushAsync(cancellationToken);
```

Tagging uses version counters stored in the underlying cache. Flushing a tag increments its version, making previous values unreachable without scanning keys. Old values may remain allocated until their TTL expires or the backend evicts them. `CacheManager.FlushTagAsync(tag, storeName)` flushes the tag in the application scope.

Tagged values have a bounded lifetime through `CacheOptions.MaxTaggedTtl` (30 days by default). A tagged write without a TTL uses that limit; a TTL above it throws `ArgumentOutOfRangeException`. Tag versions use random GUID tokens and expiring version metadata, not counters. The version-key TTL is the current cap plus one day and is refreshed on tagged writes. See the [0.3-to-0.4 migration guide](../migration/0.3-to-0.4.md).

A key is joined to the prefix of its scope with a colon and nothing else, the way Laravel joins a cache prefix and a key. `cacheManager.Store().SetAsync("user:7:profile", ...)` and `cacheManager.ForUser(7).SetAsync("profile", ...)` therefore write the same entry. A view only writes keys that start with its own prefix, so it never reaches a sibling scope (`ForUser(7)` cannot reach `ForUser(70)`) or a key outside its prefix; the overlap is between a view and the scopes nested under it. Keep the keys of an outer view free of the names of the scopes nested under it.

### Flushing a scope

`FlushAsync` on a scoped view removes the keys of that scope and nothing else: `cacheManager.ForUser(7).FlushAsync()` leaves every other user, every tenant and every key outside the scope alone. A scope also covers the scopes nested under it (flushing `Scope("tenant:a")` also removes `Scope("tenant:a:sub")`), and it does not reach a sibling whose name only starts with the same characters (user `1` does not reach user `10`). `Store().FlushAsync()` removes everything under the application prefix, which includes every user and tenant scope; a key that was written through the raw driver outside that prefix survives. `FlushPrefixAsync(keyPrefix)` on a scoped view removes only the keys of that scope that start with the prefix, matched literally.

This needs a store that implements `IPrefixFlushableCacheStore`: Memory, Redis and `CacheFake` do. Memcached cannot delete by prefix, so `FlushAsync` through the manager, and `MemcachedCacheStore.FlushAsync` on the raw driver, throw `NotSupportedException` instead of clearing the whole cluster; invalidate with tags there. A store that you write opts in by implementing the interface, and a type that wraps a store has to forward it. An empty prefix is rejected with `ArgumentException`, because it would match every key.

The call is complete-or-fail but not atomic. If it throws, some keys may already be gone and calling it again is safe, and a key written while it runs may survive. On Redis it scans every primary, so its cost grows with the number of keys in the database, and it throws `InvalidOperationException`, without removing anything, when a primary is not connected. Use tags for invalidation on a hot path. `tests/Naravel.Cache.Tests/ScopedFlushTests.cs` runs these cases, against real Redis and Memcached servers in CI.

## Locks

Inject `LockManager` to select a lock provider independently from the cache store:

```csharp
using Naravel.Cache;

public sealed class OrderProcessor(LockManager locks)
{
    public Task<bool> ProcessAsync(string orderId, CancellationToken cancellationToken)
    {
        var cacheLock = locks.Driver("redis");
        return cacheLock.BlockAsync(
            $"process-order:{orderId}",
            ttl: TimeSpan.FromSeconds(30),
            wait: TimeSpan.FromSeconds(5),
            callback: async ct => await ProcessOrderAsync(orderId, ct),
            cancellationToken);
    }
}
```

`ICacheLock.AcquireAsync` returns a renewable `CacheLockLease`, or `null` when another owner holds the lock. The
optional `ownerToken` is a stable acquisition identity: a null value generates one, and reacquiring with the same
identity while the lease is live is idempotent, refreshes the TTL, and returns the same lease generation and fencing
token. After expiry, the same identity receives a new, higher fencing token and a different generation-specific
`CacheLockLease.OwnerToken`. `ReleaseAsync` and `RenewAsync` require that lease token, not the stable acquisition
identity. A stale generation therefore cannot renew or release its replacement, even when both were acquired with
the same stable identity.

Redis stores one lease hash and one persistent counter per lock name. For example, with the configured prefix, the
keys are `<Prefix>:lock:v2:{<sha256-name>}:lease` and `<Prefix>:lock:v2:{<sha256-name>}:fence`. The lease hash contains
the stable `owner` identity, generation-specific `leaseOwner`, and `fence` fields; it expires with `PEXPIRE`, while
the counter uses `INCR` and has no TTL. The shared `{<sha256-name>}` hash tag keeps both keys in one Redis Cluster
slot. One Lua script compares the stable identity, increments the counter for a new generation, and writes the lease
fields atomically; renewal and release compare `leaseOwner` inside their scripts. Memory uses an atomic in-process
lock with the same identity/generation distinction and a per-name counter that is not reset while the process lives.
For a rolling upgrade, a v2 lease created by an older version has no `leaseOwner`; reacquiring that same identity
throws an explicit error and leaves the lease untouched until its existing TTL expires. Drain old lock users or allow
their leases to expire before retrying those operations.

The public `FencingGuarantee` has three values:

| Provider | Guarantee | Meaning |
|---|---|---|
| Memory | `MonotonicWithinProcess` | Tokens increase while this process and its counter state remain alive. |
| Redis | `MonotonicWhileCounterPersists` | Tokens increase while the Redis counter persists. Redis failover or rollback can move the counter backwards. |
| Memcached | `None` | No fencing tokens or safe lock compare-and-delete operation is provided. |

`SupportsFencing` remains as a compatibility property and is true whenever `FencingGuarantee != None`.

Memcached reports `SupportsFencing == false`. Its provider is registered with `LockManager` so capability checks are
explicit, but acquisition, renewal and release throw `NotSupportedException`: Aerx does not expose a safe CAS-based
compare-and-delete operation for the lock owner. No fixed-lease or unfenced fallback is provided.

Every lease exposes its generation-specific `OwnerToken`, `FencingToken` (`null` only for a provider that reports no
fencing support), and a cooperative `CancellationToken` that is cancelled when renewal fails or ownership is lost.
Dispose it with `await using`; disposal stops renewal and releases only if that exact generation still matches.
Renewal runs approximately every third of the TTL. The `BlockAsync` and `TryRunAsync` helpers manage that lease for
the callback. These are leases, not a guarantee of mutual exclusion if work outlives lease loss: cancellation is
cooperative.

### Protecting the resource

For correctness-sensitive writes, pass `requireFencing: true` to `AcquireAsync` and make the protected resource
atomically reject any fencing token that is not greater than its last accepted token. Tokens alone do not fence a
resource that does not validate them. Redis replication is asynchronous, so failover can move its counter backwards;
use a database sequence or equivalent when hard monotonicity is required. The Redis `requireFencing: true` overload
means `MonotonicWhileCounterPersists`; it does not mean fencing remains safe across failover or counter rollback.
Redis counters have no TTL, so unbounded
dynamic lock names grow the key set permanently; use a bounded, stable lock-name space or a deliberate cleanup
procedure. Never log the lock name when it contains user data, the owner token, or the fencing token.

Ownership, lease expiry, cooperative cancellation and fencing are separate concepts:

- **Ownership** means the current holder has the matching owner token.
- **Lease expiry** means Redis/Memory no longer proves that holder owns the lease.
- **Cooperative cancellation** means the lease's `CancellationToken` is cancelled; code that ignores it can continue.
- **Fencing** means the protected resource rejects stale tokens atomically.

`CancellationToken` is cancellation, not fencing. A write that has already started is not stopped by cancellation. The
resource must enforce the fence. For example:

```sql
UPDATE protected_rows
SET value = @value,
    accepted_fence = @fence
WHERE id = @id
  AND accepted_fence < @fence;
```

How `BlockAsync` behaves, so you can size the two durations:

- It tries to take the lock, and while it is held by someone else it retries about every 150 ms until `wait` has passed. It then returns `false` and the callback does not run. `TryRunAsync(name, ttl, callback)` is the same without waiting: one attempt, `false` when the lock is taken.
- When it returns `true`, the callback has run. The lock is released afterwards even if the callback throws; the exception then reaches your code.
- `ttl` is the lease duration, not a maximum callback runtime. `BlockAsync` and `TryRunAsync` renew the lease while the callback runs; if renewal fails, the lease token is cancelled and the callback must cooperate to stop before another owner proceeds.
- `ReleaseAsync(name, token)` returns `false` when the token is not the current owner's, for example after the lock expired and someone else took it. It does not throw.

### Automatically renewed leases

```csharp
var cacheLock = locks.Driver("redis");
await using var lease = await cacheLock.AcquireAsync(
    "import:nightly",
    ttl: TimeSpan.FromSeconds(30),
    requireFencing: true,
    cancellationToken: cancellationToken);
if (lease is null) return;

await RunImportAsync(lease.CancellationToken);
```

The lease renews until disposed or lost. Its `CancellationToken` is cancelled on renewal failure or lost ownership; callers that need fencing pass the lease's `FencingToken` to their resource and enforce `token > lastSeen` atomically. `BlockAsync` waits for the lease and runs its callback; `TryRunAsync` makes one immediate attempt. Both also renew until callback completion and propagate `CacheLockLostException` if the callback finishes after lease loss. The direct lease API is useful when the work needs access to owner/fencing identity or when it owns a longer-lived object.


## Rate limiting

Register a fixed-window limiter against a named cache store:

```csharp
builder.Services.AddNaravelRateLimiter("redis");
var decision = await limiter.AttemptAsync("login", subjectKey, 5, TimeSpan.FromMinutes(1), cancellationToken);
```

Inject `IRateLimiter` where it is used. Each policy and subject has an isolated bucket; subject keys
are hashed before being placed in cache keys. The first permitted attempt starts the fixed window.
Every attempt, rejected ones included, adds one to the counter, but none of them extends the window.
`RateLimitDecision` exposes `Allowed`, `Remaining`, and `RetryAfter`; `ClearAsync` resets one
policy/subject bucket. Use `System.Threading.RateLimiting` for process-local policies and Cache-backed
limiting only when all instances share a supported backend counter (Redis); the Memory store counts
per process and Memcached does not support counters.

Complete example: throttle a login endpoint to 5 attempts per minute per IP and account. `IAuthService` and `LoginRequest` stand for your own code.

```csharp
using Naravel.Cache.RateLimiting;

// Program.cs: a shared Redis store, so every instance counts the same attempts.
builder.Services.AddNaravelCache(builder.Configuration).AddNaravelRedisCache(builder.Configuration);
builder.Services.AddNaravelRateLimiter("redis");

app.MapPost("/login", async (LoginRequest body, HttpContext http, IRateLimiter limiter, IAuthService auth, CancellationToken ct) =>
{
    var subject = $"{http.Connection.RemoteIpAddress}:{body.Email.ToLowerInvariant()}";   // one bucket per IP and account

    var decision = await limiter.AttemptAsync("login", subject, 5, TimeSpan.FromMinutes(1), ct);
    if (!decision.Allowed)
    {
        http.Response.Headers.RetryAfter = ((int)Math.Ceiling(decision.RetryAfter.TotalSeconds)).ToString();
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    }

    if (!await auth.CheckAsync(body.Email, body.Password, ct))
        return Results.Unauthorized();                       // the failed attempt stays counted

    await limiter.ClearAsync("login", subject, ct);          // RateLimiter::clear after a successful sign-in
    return Results.Ok();
});
```

`Remaining` tells you how many attempts are left in the window, for example to send an `X-RateLimit-Remaining` header.

`ICacheStore.IncrementAsync(key, by, ttl)` atomically increments a counter and only applies TTL when
the key is created. Redis performs increment and first-expiry assignment in one Lua operation; Memory
coordinates with its per-key lock. Memcached counters remain unsupported under MCD-003 because Aerx
cannot guarantee atomic Add-only, TTL-bounded creation. `CacheRateLimiter` and `Naravel.Routing.Cache`
shared throttling use these counter calls and therefore also require Memory or Redis. A Memcached call
throws `NotSupportedException` naming the selected store and the counter-creation limitation; later
increments on supported providers never slide the fixed-window boundary.

**Local versus distributed.** The limit is shared by exactly the processes that share the counter:

| Backend | Counter shared across replicas | What the limit means with N replicas |
|---|---|---|
| Redis | yes (atomic Lua increment) | one limit for all replicas |
| Memory | **no** (per process) | **each replica admits the full limit**, so the effective limit is N times higher |
| Memcached | **not supported** | MCD-003 disables counters. `CacheRateLimiter` propagates a `NotSupportedException` naming the store and reason; `Naravel.Routing.Cache` treats it as a store failure and follows the policy's configured failure mode (local fallback by default). Use Redis or Memory. |
| route `throttle` middleware | **no** by default (`System.Threading.RateLimiting`, per process). `Naravel.Routing.Cache` counts in the store you name, with its own one-call counter (it does not use `IRateLimiter`) | default store: same as Memory; shared store: Redis |

Failure behaviour: the limiter takes no lock, so `AttemptAsync` cannot time out while waiting for one. A backend outage surfaces the backend's exception, and the call then neither admits nor rejects, so decide in the caller whether to fail open or closed. If the backend fails after the counter was incremented (in the second call, which records the start of the window), that attempt stays counted although the caller gets the exception. The counter is not rolled back if your own work after an allowed attempt fails.

A fixed window can admit up to **2x the configured limit** in a short interval across an adjacent-window
boundary (for example, the full limit just before expiry and another full limit just after reset). This is
not a rolling-window guarantee; use `System.Threading.RateLimiting` with a sliding window for local limits
that need that behavior.

The limiter takes no lock. Each attempt is one atomic `IncrementAsync(key, 1, window)` on the selected store, which also fixes the end of the window when it creates the counter. The count that call returns decides the outcome, so concurrent attempts, even from different instances, never receive the same count. A second key holds the time the window began and is used only to work out `RetryAfter`; when it is missing or stale (the first attempt has not written it yet, or the key was evicted), the attempt records the current time, which can only make `RetryAfter` longer than the true remainder and never changes whether an attempt is admitted. `ClearAsync` removes both keys. The `lockManager` argument of the `CacheRateLimiter` constructor is ignored and stays so that existing code keeps compiling.

The limiter emits `naravel.cache.ratelimiter.allowed`, `naravel.cache.ratelimiter.rejected`, and a
duration histogram through the `Naravel.Cache` meter, plus an `ActivitySource` span. Metric tags use
only limiter name and outcome, never the subject key.

The Memory throughput benchmark is `MemoryRateLimiterAttempt` in
`benchmarks/Naravel.Benchmarks/QueueAndCacheBenchmarks.cs`. Run it in Release mode with:

```sh
dotnet run -c Release --project benchmarks/Naravel.Benchmarks -- --filter '*MemoryRateLimiterAttempt*' --job short
```

## Errors

Calling a method wrongly fails fast with a standard .NET exception. The messages below are the ones the code raises.

| When | Exception and message |
|---|---|
| A blank `key`, lock `name` or scope | `ArgumentException` (`ArgumentNullException` for `null`) |
| `ForUser(null)` | `ArgumentNullException` |
| `Tags()` with no non-empty tag | `ArgumentException`: `At least one non-empty cache tag is required.` |
| `IncrementAsync(key, by, ttl)` with `by` or `ttl` of zero or less on a supported counter provider | `ArgumentOutOfRangeException` |
| Any Memcached counter operation | `NotSupportedException`: `The Memcached cache store '<name>' does not support counter operations because Aerx cannot guarantee atomic TTL-bounded counter creation. Use a Memory or Redis store.` |
| `AcquireAsync`, `BlockAsync` or `TryRunAsync` with a `ttl` of zero or less, or `BlockAsync` with a negative `wait` | `ArgumentOutOfRangeException` |
| `AcquireAsync(requireFencing: true)` on Memcached | `NotSupportedException`: `Memcached locks do not support fencing.` |
| Any Memcached lock acquisition, renewal or release | `NotSupportedException`: `Memcached locks are unavailable because this provider cannot safely compare and delete lock owners.` |
| `AttemptAsync` with `maxAttempts` or `window` of zero or less | `ArgumentOutOfRangeException` |
| A store name that is not registered | `DriverNotRegisteredException`: `Driver 'x' is not registered for ICacheStore. Available drivers: …` |
| `Store()` on an async-only store not yet created | `InvalidOperationException`; call `DriverAsync` first (see [Select a store](#select-a-store)). |
| The token is cancelled | `OperationCanceledException` |
| The backend is down | The backend client's own exception, unchanged (for Redis, the StackExchange.Redis exception). |

Foundation's own errors (no default store, a disposed manager) are listed in the [Foundation guide](foundation.md#errors).

`CacheFake` assertions throw `InvalidOperationException` with these messages:

| Assertion | Message |
|---|---|
| `AssertHas("k")` on a missing or expired key | `Expected cache key 'k' to exist, but it does not.` |
| `AssertHas<int>("k")` when the value is a string | `Cache key 'k' holds String, not Int32.` |
| `AssertMissing("k")` on a stored key | `Expected cache key 'k' to be missing, but it exists.` |
| `AssertEmpty()` with two keys left | `Expected an empty cache, but found 2 key(s): a, b.` |

## Provider behavior and limitations

| Provider | Value handling | Counter behavior | Lock behavior | Flush behavior |
|---|---|---|---|---|
| Memory | Typed in-process values | Atomic process-local counters | Process-local renewing leases with monotonically increasing per-name fencing tokens | Removes keys tracked by that store instance, or only those under a prefix |
| Redis | JSON via `System.Text.Json` | Atomic counters using Lua | Distributed renewing leases with persistent per-name fencing counters and owner-checked scripts | Scans and deletes only keys under the configured prefix, or under the scope's prefix; never the keys of locks; throws when a primary is not connected |
| Memcached | Integral values use invariant UTF-8 bytes; other values use `System.Text.Json` UTF-8 bytes; `ttl: null` means no expiry | Unsupported; increment/decrement calls throw `NotSupportedException` | Registered as an explicit capability, but acquisition/renewal/release throw because safe CAS owner comparison is unavailable; fencing is unsupported | A scope or `Store()` flush through `CacheManager` throws `NotSupportedException`. `MemcachedCacheStore.FlushAsync` called on the raw driver throws `NotSupportedException` too, because the only flush Memcached has clears every key on every node, including other applications |

Use tag invalidation instead of `FlushAsync` when using Memcached or when only a subset of keys should be invalidated. Memcached expires values at whole-second granularity. For `SetAsync`, Naravel adds a one-second safety margin: it uses a rounded-up relative expiry below the 30-day protocol boundary and a rounded-up absolute Unix deadline at or above it. This prevents early expiry at the server's second boundary and may retain a value for up to almost two seconds longer than requested. If the adjusted absolute deadline exceeds Memcached's 32-bit expiry range, `SetAsync` throws `ArgumentOutOfRangeException` rather than wrapping; `TimeSpan.MaxValue` remains the no-expiry sentinel. This policy does not add a one-second minimum to the shared cache contract and does not apply to counters; Memcached counters remain unsupported under MCD-003. A zero or negative TTL removes the key; `ttl: null` means no expiry. The provider uses Aerx 3.4.4 and registers Naravel's `ICacheStore`; it does not register `IDistributedCache`. Its wire representation differs from the 0.3.0 Enyim transcoder format, so use a new key prefix or allow existing entries to expire when upgrading. Existing native counter entries without payloads are treated as missing and are not automatically deleted.

Lock operations emit the `naravel.cache.lock.operations` counter and `Naravel.Cache` activity spans with only operation
and outcome tags. They never include a lock name, owner token or fencing token. Memory state is not shared across app
instances. Redis is the distributed option for multi-server cache and locks.

`tests/Naravel.Cache.Tests` includes a shared value-store contract for Memory, Redis and Memcached, and counter contracts for the supported Memory and Redis stores. Rate-limiter tests cover fixed-window boundaries, clearing, named-store isolation, cancellation, Fake behavior and Meter/Activity output. Set
`NARAVEL_TEST_REDIS=host:port` or `NARAVEL_TEST_MEMCACHED=host:port` to run the corresponding live
provider test; without the variable, xUnit skips it. CI runs both against service containers.

## Test fake

`Naravel.Cache.Testing.CacheFake` is an in-memory `ICacheStore` for application tests. Inject it where `ICacheStore` is expected and assert on what is cached; no Redis, no Memcached and no `IMemoryCache`.

```csharp
var clock = new ManualClock();                 // your TimeProvider subclass
var cache = new CacheFake(timeProvider: clock);
await sut.RememberProfileAsync(42);

cache.AssertHas<Profile>("profile:42");
clock.Advance(TimeSpan.FromMinutes(11));       // expiry follows the clock, so no sleeping
cache.AssertMissing("profile:42");
```

It follows the Memory store (typed values, first-write-only TTL on `IncrementAsync(key, by, ttl)`), keeps no tags or locks, and passes the same shared store contract. `Keys`, `AssertHas`, `AssertMissing`, `AssertEmpty` and `Reset` are its inspection API. Closes AUDIT D-23 for the cache half.

The snippets in this guide (basic operations, `RememberAsync`, scopes and tags, locks, the login throttle) are run against the Memory store by `tests/Naravel.Cache.Tests/DocsExampleTests.cs`. Change one, change the other. The Redis and Memcached variants are covered by the provider tests.
