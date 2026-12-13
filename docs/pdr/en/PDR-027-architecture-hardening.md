# PDR-027 — Architecture hardening

## Native-first verdict

Use native .NET and provider primitives already present: `TimeProvider`, asynchronous I/O, atomic file moves,
provider-native atomic operations, and bounded `System.Diagnostics` instrumentation. Naravel-specific code is justified
only where it closes a correctness gap those primitives do not close. Do not add a dependency or imitate PHP mechanics.

**Status: ACCEPTED — owner-approved 2026-12-02.** This PDR records the final four-stage design. It authorizes the
decisions and planned compatibility changes below; it does not claim that any finding is implemented or released.
R36 targets 0.4.0. Preserve the published 0.3.0 tag and package artifacts.

## Scope and evidence

R36 tracks the architecture findings and decisions in
[OWNER-DECISIONS.md](../../audits/package-architecture/OWNER-DECISIONS.md) and
[FINDINGS.md](../../audits/package-architecture/FINDINGS.md). Before implementation, re-check current source, tests,
public API baselines, package metadata and provider registration. The four ordered work packages and their exact
`Touch:` boundaries are recorded in the corresponding stage files and ROADMAP.md.

## R36.1 — Foundations

Owner-approved constructor-signature breaks are allowed for this stage; do not retain compatibility overloads or
`[Obsolete]` shims. Any new public members still require XML documentation and `PublicAPI.Unshipped.txt`.

1. **AD-006 / AD-012 — TimeProvider:** register shared Cache and Queue services, respect a host-supplied provider, and
   default to `TimeProvider.System`. Every time-dependent Cache and Queue class takes `TimeProvider` as a constructor
   dependency resolved from DI. Use `GetUtcNow()` for wall-clock values, `GetTimestamp()`/`GetElapsedTime()` for elapsed
   time, `CreateTimer` for timers, and `Task.Delay(delay, timeProvider, ct)` for delays. Remove clock properties from
   module options. The stricter R36.1 implementation instruction supersedes the earlier plan to preserve concrete
   public constructors: changed constructor signatures are intentional 0.4.0 breaking changes, with no compatibility
   overloads or `[Obsolete]` shims. Move affected signatures from the shipped baseline to Unshipped under the
   owner-approved pre-1.0 change and record the baseline change in the audit.
   Static Cache lock-wait extensions cannot receive a constructor dependency, so they accept an optional
   `TimeProvider` parameter and default to `TimeProvider.System`.
   A directly pushed `QueuedMessage` gets default `CreatedAt` and `AvailableAt` values from the driver's provider;
   explicitly supplied timestamps remain unchanged.
   Add `Microsoft.CodeAnalysis.BannedApiAnalyzers` and a repository `BannedSymbols.txt` as a development-only
   dependency, with RS0030 treated as an error for library projects. The rules prohibit direct wall-clock APIs,
   `Stopwatch`, and `Task.Delay` overloads without `TimeProvider`. Because the analyzer is enabled for every project
   under `src/`, replace existing violations across `src/`, not just Cache and Queue; inject `TimeProvider` into
   additional modules where their production logic needs wall-clock or elapsed-time behavior. Use
   `Microsoft.Extensions.TimeProvider.Testing` only in focused test projects for deterministic expiry/delay tests.
   `MemoryCacheStore` uses the provider for counter-window expiry decisions; physical cleanup follows the relative
   expiration behavior of the native `IMemoryCache`.
2. **AD-004 — Redis initialization:** use one async-lazy connection task per named Redis connection and await it in
   Redis-backed Cache and Queue operations. Preserve the manager-owned shared multiplexer. Discard faulted or cancelled
   tasks so a later call retries. The public connection contract is asynchronous: `IRedisConnection` exposes
   `ValueTask<IConnectionMultiplexer> GetMultiplexerAsync(CancellationToken)` and inherits `IAsyncDisposable`; the
   synchronous `Multiplexer` property is removed without a compatibility shim. `RedisManager.FromConnectionString`
   returns a lazy handle and does not connect at construction.
   **Owner-approved resolution of the original contract conflict:** the published synchronous property made direct Redis
   initialization synchronous, while the initial no-new-public-API rule prohibited an async alternative. The options
   considered were to retain the synchronous property as an exception or stop and report the conflict. The owner instead
   approved removing the property and replacing it with `GetMultiplexerAsync`; do not add a sync wrapper. `Manager.DriverAsync`
   remains a cheap driver-handle resolution and does not open the multiplexer; connection resolution and connection
   establishment are separate operations. The async-lazy is awaited only by `GetMultiplexerAsync` or dependent async
   Cache/Queue operations.
   `ConnectOnStartup` warms configured `Redis:Stores` only (default `true`); a failure logs the exception type and
   startup continues by default. `FailFastOnStartup` defaults to `false`; when true, the failure propagates and host
   startup fails. Startup cancellation propagates. `ConnectOnStartup: false`, runtime `Extend` connections and newly
   added configuration stores connect lazily on first async use. A connection already in flight during a reload remains
   owned until its borrowers are safe to retire and is disposed exactly once with the manager.
   Remove `Task.Run` around Memcached increment/decrement. Use the pinned client’s native async counter APIs if present;
   otherwise evaluate and record genuinely non-blocking alternatives, including dependency replacement, before choosing
   or swapping the client. A synchronous network call on a thread-pool thread is not an acceptable fallback.
   **Memcached evaluation and choice (before dependency change):** the pinned `EnyimMemcachedCore` 3.5.2
   `IMemcachedClient` source has synchronous `Increment`/`Decrement` only, so it cannot satisfy this contract. A custom
   asynchronous protocol implementation would duplicate topology, authentication, and wire-protocol maintenance;
   it is rejected. `MemcachedSharp` 1.1.0 exposes async counters and is Apache-2.0, but its NuGet package dates to
   2014, its repository has had no push since 2017, and its small standalone API is a poor fit for this provider;
   it is rejected. `Smith.AsyncMemcachedClient` 0.7.5 is a legacy CodePlex-era package and is also rejected.
   The initial selection was `VIEApps.Enyim.Caching` 10.10.2609.2: its `IMemcachedClient` exposes native `IncrementAsync` and
   `DecrementAsync`, preserves the Enyim API family and its server-pool/authentication model, and targets
   .NET Standard 2.0 with Microsoft.Extensions 10.0 dependencies. Its source license is Apache-2.0. The NuGet package
   was published 2026-09-09 and its repository had active commits in 2026; it is not NuGet-verified and is maintained
   by a small upstream organization, so maintenance continuity remains a dependency risk. It adds transitive
   `Microsoft.IO.RecyclableMemoryStream`, `MsgPack.Cli`, and Newtonsoft BSON packages. This trade-off is accepted for
   0.4.0 to retain truly asynchronous counter I/O without maintaining a private protocol client.
   **Implementation finding:** this client preserves the Enyim namespace and protocol/configuration model, but is not
   source- or binary-compatible with the old provider API: `GetAsync` returns the decoded value rather than a result
   wrapper, expiry-bearing writes use `StoreAsync(StoreMode, ..., TimeSpan, CancellationToken)`, and DI uses
   `AddMemcached` with `MemcachedClientOptions`. The provider adapts to those verified signatures and keeps the
   existing cache-store API; applications that directly depended on the old transitive Enyim package must add their
   own dependency or migrate. Counter operations use native `IncrementAsync`/`DecrementAsync` overloads and forward
   cancellation. This is the owner-approved 0.x dependency break, not a reason to retain `Task.Run`.
   **Client lifetime correction from provider integration CI:** upstream `AddMemcached` registers
   `MemcachedClient.GetInstance(IServiceProvider)`, which returns a process-wide static instance. Disposing one DI root
   disposes that instance and sets its `Pool` to null, so another root can receive the disposed client and fail in
   `PerformStoreAsync`. The package also caches the first `ILoggerFactory` process-wide, and its configuration/client
   constructors assign the host-owned factory there; disposing that host makes later client creation fail with
   `ObjectDisposedException`. At that investigation stage, Naravel constructed the package configuration and client
   with `NullLoggerFactory.Instance`, avoiding retention of a disposed host factory, and exposed `IDistributedCache`
   through a non-owning adapter. The later owner-approved API boundary below removes that adapter and the registration;
   the no-op logger rationale remains relevant only to the VIEApps implementation being replaced.
   Evidence: [VIEApps client construction and disposal](https://github.com/vieapps/Enyim.Caching/blob/a2451389929eecca69fed7ddc5e99b87f7f3c93a/MemcachedClient.cs),
   [VIEApps static logger](https://github.com/vieapps/Enyim.Caching/blob/a2451389929eecca69fed7ddc5e99b87f7f3c93a/Enyim.Utils.cs),
   and [VIEApps DI usage documentation](https://github.com/vieapps/Enyim.Caching/blob/a2451389929eecca69fed7ddc5e99b87f7f3c93a/README.md#usage-of-aspnet-core-2x-apps).
   Evidence: [VIEApps package metadata](https://api.nuget.org/v3-flatcontainer/vieapps.enyim.caching/10.10.2609.2/vieapps.enyim.caching.nuspec),
   [VIEApps async client API](https://github.com/vieapps/Enyim.Caching/blob/a2451389929eecca69fed7ddc5e99b87f7f3c93a/IMemcachedClient.cs),
   [VIEApps license](https://github.com/vieapps/Enyim.Caching/blob/a2451389929eecca69fed7ddc5e99b87f7f3c93a/LICENSE.md),
   [MemcachedSharp metadata](https://api.nuget.org/v3/registration5-semver1/memcachedsharp/1.1.0.json),
   and [MemcachedSharp repository activity](https://api.github.com/repos/bcuff/MemcachedSharp).
   **Service-backed CI finding and revised client decision:** the VIEApps per-root lifetime correction removed the
   disposed shared-client failure, but later Memcached CI still failed intermittently with `Failed to obtain socket
   from pool` and `Unable to locate node`. The pinned client's `PooledSocket.TryConnect` calls
   `Socket.ConnectAsync(SocketAsyncEventArgs)` and waits on an event without checking its Boolean return value.
   When the operation completes synchronously, the completion event is not raised; the code therefore waits until its
   timeout and rejects the socket. The .NET 10-compatible VIEApps 10.10.2610.3 package still points to upstream
   commit `2826f512b8513ee2eb744016c2f12ea0c2331b7f`, where that code is unchanged; upgrading within that line is
   not a fix. Evidence: [VIEApps package 10.10.2610.3 metadata](https://api.nuget.org/v3-flatcontainer/vieapps.enyim.caching/10.10.2610.3/vieapps.enyim.caching.nuspec),
   [VIEApps socket connect implementation](https://github.com/vieapps/Enyim.Caching/blob/2826f512b8513ee2eb744016c2f12ea0c2331b7f/Memcached/PooledSocket.cs),
   and [PooledSocket file history](https://github.com/vieapps/Enyim.Caching/commits/main/Memcached/PooledSocket.cs).
   The replacement candidate is `Aerx.Memcached` / `Aerx.Memcached.Client` 3.4.4. Its NuGet package was published
   2026-09-17, targets `net8.0` and `net10.0`, and is MIT-licensed. Its published client interface exposes native
   `IncrAsync` and `DecrAsync`; the source awaits `Socket.ConnectAsync(EndPoint, CancellationToken)`, uses async
   `NetworkStream.ReadAsync` and `Socket.SendAsync`, and wraps connection timeout with `WaitAsync`, so synchronous
   completion is observed rather than mistaken for a missing event. The upstream repository had a maintenance commit
   on 2026-09-17 and includes counter and socket-pool tests. Trade-offs: this is a smaller, less widely adopted client
   than Enyim (the latest Aerx package had about 39,000 NuGet downloads when evaluated), uses its own binary protocol,
   hash-ring, and result APIs, and adds Aerx.ConsistentHash, MessagePack, Newtonsoft.Json.Bson, OpenTelemetry.Api,
   Polly, Polly.Contrib.WaitAndRetry, and MoreLinq dependencies. The `Aerx.Memcached` registration package adds Microsoft.Extensions.DiagnosticAdapter,
   Prometheus.Client, and OpenTelemetry.Extensions.Hosting. Use its published registration to avoid copying the
   upstream hash-ring/node graph; disable optional diagnostics/tracing for Naravel's registration and replace its
   scoped client registration with one singleton per Naravel service provider. The Aerx `MemcachedClient<TNode>` itself
   is not disposable; `CommandExecutor<TNode>` exposes `RemoveSocketPoolForNodes` but does not implement disposal, and
   `MemcachedMaintainer<TNode>` stops/disposes its timers without disposing the executor's pools. Naravel's owned client
   therefore implements `IAsyncDisposable` and closes the socket pools for the configured nodes when its service
   provider is disposed. The package-level integration and its additional dependencies are accepted to keep the
   provider on the supported upstream composition.
   The package minimums `MessagePack` 3.1.4 and `OpenTelemetry.Api` 1.14.0 are affected by published advisories;
   Naravel pins their compatible patched versions 3.1.12 and 1.15.3 centrally. Evidence:
   [MessagePack advisory](https://github.com/advisories/GHSA-qhrr-8q5h-9q3h) and
   [OpenTelemetry advisory](https://github.com/advisories/GHSA-g94r-2vxg-569j).
   **Owner-approved API boundary:** the Memcached provider supports Naravel's `ICacheStore` only. Do not register
   `IDistributedCache`, add a Memcached-specific `IDistributedCache` adapter, or wrap the Aerx client to preserve the
   old registration. `IDistributedCache` sliding expiration cannot be represented by `ICacheStore`'s fixed TTL without
   extra non-atomic reads and writes. The general `IDistributedCache`-over-`ICacheStore` idea remains deferred in the
   backlog until its semantics have a separate PDR. The former provider registration and its test assertion were the
   only internal consumers; ASP.NET Core's other `IDistributedCache` references are general framework guidance.
   The owner-approved PR #359 client replacement also removes the public `MemcachedCacheStore` constructor that accepted
   the old Enyim interface; no compatibility overload or obsolete shim is retained. The API baseline records the removal,
   while the Aerx-backed constructor is listed as unreleased public API.
   The prior
   `EnyimMemcachedCore` candidate remains unsuitable because its counter API is
   synchronous; MemcachedSharp and Smith remain rejected as legacy. Adopt Aerx 3.4.4 for provider integration, retain
   the Naravel cache-store contract and require the real Memcached provider suite to pass before considering this client
   reliable for release. Evidence: [Aerx 3.4.4 client package metadata](https://api.nuget.org/v3-flatcontainer/aerx.memcached.client/3.4.4/aerx.memcached.client.nuspec),
   [Aerx client interface](https://github.com/aliexpressru/memcached/blob/d3447bce7d32427a1090a89008b559b9bb2abe67/src/Aer.Memcached.Client/Interfaces/IMemcachedClient.cs),
   [Aerx service registration](https://github.com/aliexpressru/memcached/blob/d3447bce7d32427a1090a89008b559b9bb2abe67/src/Aer.Memcached/ServiceCollectionExtensions.cs),
   [Aerx maintainer lifecycle](https://github.com/aliexpressru/memcached/blob/d3447bce7d32427a1090a89008b559b9bb2abe67/src/Aer.Memcached/Infrastructure/MemcachedMaintainer.cs),
   [Aerx command executor](https://github.com/aliexpressru/memcached/blob/d3447bce7d32427a1090a89008b559b9bb2abe67/src/Aer.Memcached.Client/CommandExecutor.cs),
   [Aerx async socket implementation](https://github.com/aliexpressru/memcached/blob/d3447bce7d32427a1090a89008b559b9bb2abe67/src/Aer.Memcached.Client/ConnectionPool/PooledSocket.cs),
   [Aerx release commit](https://github.com/aliexpressru/memcached/commit/d3447bce7d32427a1090a89008b559b9bb2abe67),
   and [Aerx MIT license](https://github.com/aliexpressru/memcached/blob/d3447bce7d32427a1090a89008b559b9bb2abe67/LICENSE).
   **Aerx API mismatch and Naravel's wire representation:** Aerx exposes typed `GetAsync<T>` results, not an untyped
   raw lookup that can implement `ICacheStore.ExistsAsync` for arbitrary value types. Its `BinarySerializer` dispatches
   on the stored type flag, so probing an arbitrary value as `object` or `string` is not a safe existence check.
   Naravel therefore stores every cache value as raw `byte[]` (Aerx's raw-data flag): integral counter values use
   invariant UTF-8 decimal bytes so Memcached's native arithmetic commands can update them; other values use
   `System.Text.Json` UTF-8 bytes and are deserialized as the caller-supplied `T`. This avoids resolving a CLR type from
   stored data and makes existence checks type-independent. This changes the Memcached wire format; existing entries
   written by 0.3.0 may not be readable and applications should use a new store/application prefix or let old entries
   expire. No new public cache API or serialization dependency is introduced; the changed constructor signature is
   recorded in the public API baseline above.
   **Prior VIEApps failure evidence:** CI run [47489759087](https://github.com/km-arc/Naravel/actions/runs/47489759087)
   reports `NullReferenceException` through `MemcachedClient.PerformStoreAsync` →
   `MemcachedClient.StoreAsync` → `MemcachedCacheStore.SetAsync`. The null receiver is `Pool`: the VIEApps constructor
   initializes it, `Dispose()` calls `Pool?.Dispose()` and then assigns `Pool = null`, and `PerformStoreAsync` later
   dereferences `Pool.Locate(...)`. Its `GetInstance(IServiceProvider)` returns one static `_Instance`, so disposing
   one DI root leaves the next root with that same client and a null pool. This is separate from the later socket-pool
   connection failures: the focused diagnostic in run [47501472673](https://github.com/km-arc/Naravel/actions/runs/47501472673)
   recorded unsuccessful stores (`Failed to obtain socket from pool` / `Unable to locate node`). The raw-store flush
   assertions failed because `SetAsync` ignored those unsuccessful store results and the subsequent existence check
   found no key; `MemcachedCacheStore.FlushAsync` throws before contacting the client, so neither `flush_all` timing nor
   tag/version keys caused that failure. Aerx's own `FlushAsync` sends a cluster-wide flush, but Naravel must not call it.
   Naravel now surfaces unsuccessful client results instead of silently treating them as successful cache operations.
   **Aerx provider-test lifecycle evidence:** CI run [47513113626](https://github.com/km-arc/Naravel/actions/runs/47513113626)
   exposed a separate fixture issue. The real-server tests built a bare `ServiceProvider` without starting an `IHost`,
   so Aerx's registered `MemcachedMaintainer<Pod>` hosted service never populated `INodeLocator<Pod>`; operations
   consequently failed because no node was available. Starting the host runs the maintainer, but its initial rebuild
   is scheduled asynchronously, so the tests now wait with a bounded timeout for the locator to contain a node before
   exercising the provider. This is a test-harness correction, not a runtime client change. The fix covers the shared
   cache contract, serializer round trips, set/get/counter smoke test, Memcached rate-limiter tests, and scoped-flush
   tests. Source evidence: the pinned
   [Aerx service registration](https://github.com/aliexpressru/memcached/blob/d3447bce7d32427a1090a89008b559b9bb2abe67/src/Aer.Memcached/ServiceCollectionExtensions.cs)
   registers the
   [maintainer lifecycle](https://github.com/aliexpressru/memcached/blob/d3447bce7d32427a1090a89008b559b9bb2abe67/src/Aer.Memcached/Infrastructure/MemcachedMaintainer.cs),
   whose startup schedules the initial node rebuild.
   **Counter integration evidence:** CI run [47514918686](https://github.com/km-arc/Naravel/actions/runs/47514918686)
   then ran the real Memcached tests and found eight counter failures. Naravel's old increment path issued a separate
   `StoreAsync(StoreMode.Add)` and returned the requested initial amount when that call reported success before trying
   the native increment. The cache contract, rate-limit concurrency, expiry, and overflow assertions showed that this
   check-then-update path did not preserve existing counter values in the service run. The fix uses Aerx `IncrAsync`
   directly with `amountToAdd = by` and `initialValue = by`, which initializes a missing item or atomically increments
   an existing one in a single command. Decrement similarly uses `DecrAsync` with `initialValue = 0`, preserving the
   floor-at-zero behavior without a separate store. The Aerx interface documents both native operations and their
   initial-value parameters. [MemcachedProviderTests.cs](../../../tests/Naravel.Cache.Tests/MemcachedProviderTests.cs)
   now rejects the extra store request and covers overflow without a service. The real-server
   `MemcachedCacheStoreContractTests.Shared_contract` invokes `AssertBasicOperationsAsync`, which covers 16 concurrent
   increments and non-extending TTL expiry; `MemcachedRateLimiterServerTests.Replicas_share_one_limit` covers concurrent
   counters across two instances, and `MemcachedRateLimiterServerTests.A_ttl_increment_expires_on_the_server_instead_of_becoming_permanent`
   checks counter expiry. `MemcachedProviderTests.Real_server_set_get_counters_and_overflow` checks overflow against
   Memcached. These tests run in the provider integration workflow.
3. **AD-007 — Redis secret retention:** resolve configured Redis settings from `IOptionsMonitor` at connect/reconnect
   time, build `ConfigurationOptions`, and avoid retaining a separate raw connection string in a registry closure.
   `FromConnectionString` retains parsed `ConfigurationOptions` to support a caller-supplied connection and retry, not
   the original raw string instance; a reflection regression test checks the registry closure after a successful open.
   Foundation's store-reload fingerprint must also avoid retaining plaintext values: compute a per-manager keyed
   HMAC-SHA256 over the existing structural fingerprint and retain only the digest, preserving reload comparisons
   without a long-lived raw settings copy. Zero the transient byte buffer and test that the retained fingerprint
   contains neither the configured connection string nor its host/password text.
   Credentials necessarily remain in process memory through the parsed options, configuration provider and multiplexer.
   This reduces redundant retention but does not eliminate credential lifetime in process memory.

The approved removal of `IRedisConnection.Multiplexer` is recorded as `*REMOVED*` in the Unshipped API baseline. The
Redis connection implementation also supports synchronous disposal because Foundation's manager recognizes both
disposal conventions; the public `IRedisConnection` contract requires `IAsyncDisposable`. Foundation's synchronous
manager disposal now rejects owned async-only drivers and directs callers to `DisposeAsync`, rather than blocking on
their asynchronous cleanup.

## R36.2 — Cache semantics

Compatibility changes are authorized under OD-09 and must be called out in `[Unreleased]` and the 0.4.0 migration
guide.

1. **AD-005 — Bounded tag lifetime:** add `CacheOptions.MaxTaggedTtl`, a positive `TimeSpan` defaulting to 30 days.
   A tagged write without a TTL uses the cap; a TTL above the cap throws `ArgumentOutOfRangeException` (no silent
   clamp). Tag versions are random GUID/ULID tokens, never counters. Version-key TTL is the current cap plus one day,
   refreshed on each tagged write using current options so reload applies on the next write. No maximum cap beyond a
   positive `TimeSpan` is imposed. Providers unable to preserve the lifecycle reject tagged operations explicitly.
2. **MCD-003 — Counter contract:** all Cache drivers expose non-negative counters; decrement floors at zero and
   increment overflow throws explicitly. Redis decrement uses atomic Lua. Memcached uses native async counters if the
   pinned client has them. Otherwise evaluate true non-blocking alternatives, including a dependency replacement, and
   record the choice here; do not retain `Task.Run` around synchronous network calls. Use one shared contract-test base
   inherited by drivers.
3. **MCD-008 — Memcached topologies:** one client per normalized topology key, including sorted servers and
   authentication/protocol settings. Equal topologies share; different ones stay isolated. Use reference-counted,
   exactly-once disposal and hot-reload-safe retirement.
4. **AV-007 / CCH-007 — Telemetry:** provide one Meter and ActivitySource for cache-store and lock operations. Tags are
   limited to store name, operation and result; never emit keys, values, subjects, tokens or secrets. Limiter labels
   come only from registered policies; every other name maps to the constant `unregistered`. A test with 1,000 distinct
   unregistered names must produce one series.

### R36.2 implementation evidence

- R36.2 uses random GUID generation tokens and bounded version metadata for tags. A 31-day or other
  TTL above Memcached's 30-day relative-expiration threshold is handled by Aerx 3.4.4: its
  `ExpirationCalculator` converts `TimeSpan` inputs to an absolute Unix-time value, so it does not pass
  31 days as a short relative lifetime. Docker was unavailable in the local environment, so the real
  Memcached 31-day boundary is verified in CI.
- Aerx 3.4.4 exposes native async `IncrAsync` and `DecrAsync`; Naravel uses them without `Task.Run`.
- Broadcasting parallel suite passed locally. The earlier solution-run
  Broadcasting stall was not reproduced by a focused parallel run, so it remains recorded as an unresolved
  timing observation rather than a fixed runtime defect.
- The flaky Memcached TTL assertion observed in R36.1 passed on rerun and passed repeated local <!-- check:allow-count -->
  provider-loop evidence. That did not establish the absence of an expiry-boundary defect. The later AV-008
  investigation confirmed early expiry on a real server: CI run [#49096510979](https://github.com/km-arc/Naravel/actions/runs/49096510979)
  observed server time cross a whole-second boundary before the client deadline, and run
  [#49097742644](https://github.com/km-arc/Naravel/actions/runs/49097742644) showed a raw one-second relative
  expiry disappear after 904 ms. The current `SetAsync` safety-margin policy and its pending repeated live verification
  are recorded in [PDR-028](PDR-028-phase5-veto-verification.md) and [AV-008](../../audits/package-architecture/ARCHITECTURE-VETOES.md).

### Memcached counter removal decision (2026-12-07)

The original Memcached TTL hypothesis is not established: a 2.5-second artificial-delay variant did not reproduce the
failure, and the owner rejected timing as the cause. The unchanged tests passed the normal and concurrent-load baseline
in CI run [#47792274178](https://github.com/km-arc/Naravel/actions/runs/47792274178).

Source verification of [pinned Aerx 3.4.4](https://github.com/aliexpressru/memcached/tree/d3447bce7d32427a1090a89008b559b9bb2abe67)
found that `IMemcachedClient.IncrAsync` and `DecrAsync` require an initial
value, expose no no-create option, and build binary increment/decrement commands (`IncrCommand.Build` and
`DecrCommand.Build`). Aerx exposes no text-protocol or meta counter path. Its `ExpirationCalculator` maps a null
expiry to Memcached's zero/no-expiry value; the binary command carries a supplied expiry for auto-creation, while
Memcached leaves an existing key's expiry unchanged. `BinarySerializer.Deserialize` returns the default for flags-0
counter responses before invoking the object serializer, so `GetAsync<byte[]>` cannot recover an old native counter's
numeric value. Conversely, `StoreAsync` with `StoreMode.Add` can create an ASCII-decimal byte payload that the raw
byte-array read path can parse. However, an increment racing with expiry can still auto-create after an Add attempt;
this cannot satisfy the release requirement that Add be the only counter-creation path. Passing TTL to every increment
would bound that race but would still violate Add-only creation.

The owner therefore chose to disable Memcached counter operations for 0.4.0 rather than weaken that requirement or
add an unapproved client/protocol implementation. `IncrementAsync` (both overloads) and `DecrementAsync` throw
`NotSupportedException` before calling Aerx. `TryGetAsync` and `ExistsAsync` treat an old untyped counter with no
payload as missing and never invoke a native increment; numeric values written with `SetAsync` remain ordinary cache
values. Existing native counters may remain in Memcached until expiry or eviction; Naravel cannot enumerate and
delete them safely by store prefix. Applications must move counter-dependent work, including Cache-backed rate
limiting, to Memory or Redis and retire any known old counter keys separately.

## R36.3 — Locks

The owner authorizes a direct redesign of `ICacheLock`; unlike earlier proposals, this is not an optional-interface
compatibility path. This is a deliberate 0.4.0 breaking change under OD-09.

1. **AD-021 / QCO-001 — Atomic unique-job ownership:** generate one opaque owner token when a unique message is
   dispatched and persist it in `QueuedMessage.UniqueOwnerToken`. Reuse that token across every retry; do not derive it
   from the delivery attempt and do not add a public lock-transfer API. The per-delivery `ReservationId` is separate
   and changes on each reservation. Lock value, owner token and fencing counter update atomically. Redis uses Lua and
   hash-tagged keys; Memory uses an internal lock. The unique-job gate removes its separate mutable owner key.
2. **Terminal queue operations gate unique-lock release:** first confirm the reservation-aware `TryAckAsync` or
   `TryFailAsync` for successful, skipped, batch-cancelled and permanently failed jobs; only then release the unique
   lock with the persisted owner token. A retry or a job released back to the queue keeps the lock and the same owner
   token. A stale delivery that fails terminal confirmation must not release the lock, invoke failure handlers or leave
   a failed-job record; it is logged at Debug without payload and counted under the bounded
   `naravel.queue.outcome{outcome=stale_reservation}` metric. `UniqueUntilProcessing` remains the explicit exception:
   its key is released when processing starts. A crash after a confirmed terminal queue operation but before lock
   release can leave the key until its TTL expires; the TTL is the recovery bound.
3. **AD-002 step 5 — Resource-side fencing:** the lock contract exposes owner token, fencing token and cooperative
   loss cancellation. A protected resource must atomically reject tokens not greater than its last accepted token.
   Redis asynchronous replication/failover can move the fencing counter backwards; state this limitation explicitly
   and recommend a database sequence where hard monotonicity is required. Dynamic lock names can cause permanent
   counter-key growth; document it. Memcached fencing is unsupported and must fail explicitly.
4. Cooperative cancellation is not fencing for a resource that does not enforce the token. Preserve this caveat in
   core docs, affected package pages and release notes.

**Owner-approved Phase 6 lease-generation decision:** `AcquireAsync.ownerToken` remains the stable idempotency identity; each lease generation gets a distinct `CacheLockLease.OwnerToken`. Reacquiring while live returns the same generation; after expiry it returns a higher fence and new lease token.
Memory compares lease tokens under its state lock. Redis stores stable `owner` separately from generation `leaseOwner`; acquire, counter increment and lease writes are atomic in Lua, while renew/release compare `leaseOwner`.
Queue envelopes persist `UniqueOwnerToken`; failed-push cleanup uses the dispatch gate's returned generation token. Legacy Redis v2 hashes without `leaseOwner` remain untouched and are not reacquired; same-identity acquisition throws until their existing TTL expires.

Owner update (2026-12-06): the owner clarified the queue ownership direction during R36.3: retries retain one stable message owner token, while
reservation identity changes per delivery. This supersedes the earlier `messageId + deliveryAttempt` proposal and the
idea of transferring ownership. The reason is that retry is the same unique job, whereas a stale worker is fenced by
its reservation-aware terminal queue operation. This choice is recorded with the owner-approved R36.3 implementation;
no separate token metadata key or public transfer method is added.

**Concurrency review corrections:** the review found that Redis acknowledgement treated a missing message hash as a
successful terminal operation when a reservation token was supplied; the script now returns stale/not-confirmed in
that case. It also found that Kafka advanced its in-memory acknowledgement tracker before the broker commit returned.
The tracker now proposes the contiguous commit candidate, performs the broker commit, and mutates its acknowledged
state only after success; a failed commit leaves the reservation retryable. Release/failure paths likewise restore
their pending reservation when committing the terminal offset fails. Focused regression tests cover a Kafka commit
failure followed by a later-offset acknowledgement and the Redis missing-message guard.

## R36.4 — Queue

1. **AD-009 — Partial batch recovery:** persist batch/member `Dispatching` state before dispatch, use deterministic
   member IDs, and mark the batch dispatched after publication. On partial failure throw
   `PartialBatchDispatchException` with batch identity and member states. Provide an idempotent reconciler and
   `ReconcileAsync(batchId)`; do not claim atomic publication across arbitrary drivers.
   The implementation uses `{batchId}-{memberIndex}` message ids and persists each serialized envelope, status,
   dispatch timestamp and optional fence. EF Core stores members in `${batchTable}Members` (default
   `QueueBatchesMembers`); Redis stores member fields in the batch hash. Reconciliation only republishes members
   still in `Dispatching`, and repository state changes validate a newer fencing token where supported. The
   Database queue driver implements id-based `PushIfAbsentAsync`; drivers without that capability remain
   at-least-once and can deliver duplicates after an ambiguous publish. Queue depends only on the dispatch-lock
   contract; `Naravel.Queue.Coordination` adapts the Cache lock lease. The default local lock is process-scoped,
   so multi-instance deployments must register a shared lock provider. A broker-side atomic batch transaction was
   rejected because the supported drivers do not share one transaction boundary. This owner-approved recovery
   contract supersedes PDR-012b's earlier prohibition on unique jobs in batches: batch envelopes retain the original
   unique owner token so a reconciler can idempotently reacquire its own lock; unique jobs remain disallowed in chains.
   Batch callbacks retain the existing at-least-once contract; without a durable callback claim, concurrent recovery
   by multiple instances may invoke the same callback concurrently, so callback handlers must be idempotent. Exactly-once
   callback side effects are not promised.
2. **AD-015 — Database connection binding:** the connection name comes only from the Database store configuration
   under `NaravelQueue:Stores`; remove separate connection override/default-store behavior. Add
   `AddNaravelDatabaseEnqueuer(storeName)`. The no-argument registration uses the default only when it is a Database
   store, otherwise fails fast. Multiple Database stores require an explicit name. Registration resolves and validates
   the selected store at host startup; a missing or non-Database explicit name fails there. The bound store name is
   written to every transactional envelope, while a conflicting `Job.Connection` or dispatch `OnConnection` is
   rejected. The former one-argument `DatabaseJobEnqueuer` constructor and `AddTransactionalEnqueue()` registration
   are removed without compatibility shims.
3. **FILE-005 — Atomic File queue writes and quarantine:** producer writes use a same-volume temporary file followed
   by `File.Move` before quarantine is added. Then move corrupt/null pending or reserved files into
   `{queue}/quarantine/` with collision-safe names, safe warnings, a metric, configured size/retention, and operator
   list/requeue/purge operations. Never rescan quarantine or expose payloads/secrets.
   The store settings are `QuarantineMaxBytes` (100 MiB per queue) and `QuarantineRetentionDays` (30 days); both
   must be positive. Retention is applied when a record is quarantined or an operator lists the folder, not by a
   background timer. When the total exceeds the cap, oldest entries are deleted first; if one new record alone is
   larger than the cap, it is retained as the sole entry so the corrupt evidence is not discarded. Quarantine names
   preserve the original pending filename and add the UTC quarantine ticks plus a collision index. Operator methods on
   `FileQueueDriver` list names only, atomically requeue a valid (including operator-repaired) envelope to its original
   pending filename, or purge the folder and return the number removed. The `.tmp` siblings used for atomic writes are
   never read or quarantined. Reclaim updates use the same atomic replacement path. A per-queue exclusive lock file
   serializes quarantine maintenance across processes; failure to acquire it within the bounded wait is surfaced.
   The `Naravel.Queue.File` meter and activity source emit only bounded `operation` and `result` tags; warning logs
   contain only a fixed reason code and no queue name, file name, payload or secret.
4. **RQM-002 — Queue size:** add `GetSizesAsync` returning `QueueSizes(Ready, Delayed, Reserved)`. Define `SizeAsync`
   consistently as Ready + Delayed, excluding reserved work. Memory, File, Database and Redis report state-specific
   counts; Redis classifies delayed sorted-set entries by due time, and RabbitMQ reports ready and delay queue message
   counts as an approximate, non-atomic snapshot. Preserve
   Kafka's documented unavailable result (`Ready = -1`, `Delayed = 0`, `Reserved = null`; `SizeAsync = -1`) and direct
   operators to approximate consumer-group lag tooling rather than introducing a second Kafka measurement path.
   Adding the interface member requires custom `IQueueDriver` implementations to implement it.
5. Add shared contract tests for cross-driver decisions. Service-backed tests run in CI whenever services are
   configured.

## Compatibility, tests and release notes

OD-09 permits breaking changes on the 0.x line when recorded in `CHANGELOG.md`. R36 is planned for 0.4.0: describe
breaking changes and migration steps in `docs/migration/0.3-to-0.4.md`; do not present planned behavior as already
shipped. Each implementation must update the relevant English guide, NuGet package page, XML documentation and
unshipped API baseline. The owner-approved R36.1 constructor breaks require removing only the superseded signatures
from the shipped baselines and recording that exception in `roadmap/AUDIT.md`; do not otherwise edit shipped entries
to make analyzers pass. No new dependency is approved unless an accepted PDR explicitly authorizes it.

Tests must prove observable contracts, including shared cross-driver behavior, failure paths, reloads, cancellation,
and provider limitations. Never log payloads, secrets, keys or owner tokens.

## Rejected alternatives

- Adding a new public async Cache store resolver for Redis initialization: rejected; use existing internal async
  resolution paths and stop if they prove insufficient.
- Silently clamping tagged TTLs: rejected; over-cap TTL is an explicit argument error.
- Using incrementing tag generations: rejected; expired/recreated generations could expose invalidated values.
- Keeping synchronous Memcached counter I/O behind `Task.Run`: rejected as not truly async.
- Keeping a separate Cache key for unique-job ownership: rejected because owner updates race with lease changes.
- Claiming fencing from lease cancellation alone: rejected; the protected resource must validate tokens atomically.
- Quarantining a possibly partial producer write: rejected; producer placement must first be atomic on the same volume.
- Claiming RabbitMQ size is a transactional snapshot: rejected.
- Calculating Kafka size from consumer offsets: rejected; keep the existing unavailable sentinel and use broker lag tooling, whose view is approximate.

## Approval

The owner approved PDR-027 and the R36 plan on 2026-12-02, including the amendments in this record. The owner’s
R36.1 implementation instruction also authorizes the development-only banned-API analyzer and test-only
`Microsoft.Extensions.TimeProvider.Testing` dependency described above. No additional PDR approval gate remains for
R36.1–R36.4. This approval does not authorize pushing, PR creation, version changes, tagging or publishing.
The Owner waived AGENTS.md's 500-line PR limit for all of Stage R36 (R36.1–R36.4) on 2026-12-05 because its
interdependent breaking changes cannot be reviewed as isolated, behaviorally complete slices. This waiver does not
change the repository-wide rule or apply outside R36.
