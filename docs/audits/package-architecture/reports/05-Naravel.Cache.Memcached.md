# Review Report — Naravel.Cache.Memcached

## Current disposition — 2026-11-26 (R35 / PDR-026)

The original source review below is a historical snapshot. The owner approved removal of the Memcached lock provider and its registration (AD-023, PR #343 merge `6f565914c710c90d6383b055034a17cc7361de08`): `Naravel.Cache.Memcached` registers cache stores only, and the shipped API contains only the cache store and registration extension. `CacheManagerIntegrationTests.Redis_and_memcached_provider_registration_adds_configured_names_without_connecting` proves cache registration remains, no Memcached lock is registered, and lock resolution fails explicitly. Main CI [run #45874555721](https://github.com/km-arc/Naravel/actions/runs/45874555721) ran on that exact merge commit and succeeded. Its Cache artifact records the regression as passed; its Queue artifact records the `RabbitMqPublishBeforeAckTests` as passed. Neither provider test suite was skipped. MCD-007 is VERIFIED CLOSED by withdrawing the unsupported provider, not by claiming that Memcached now has atomic release or fencing. The package continues to provide Memcached cache storage; its other findings remain open for their own remediation.

### Main CI at the removal merge — run #45874555721

PR #343 merged to `main` as `6f565914c710c90d6383b055034a17cc7361de08`; run #45874555721 was a `main` push on that exact commit and concluded successfully.

| CI job | Result |
|---|---|
| Provider integration tests | success |
| Build and test (ubuntu-latest) | success |
| Build and test (windows-latest) | success |
| Build and test (macos-latest) | success |
| Service image pins | success |
| Template smoke (the default application and the matrix) | success |
| Detect database changes | success |
| Database (sqlserver) | success |
| Database (postgres) | success |
| Database (mysql) | success |
| ci-ok | success |
| Publish to NuGet | skipped (non-tag run) |

The Cache and Queue provider artifacts passed with no test failures or skips. The Memcached registration regression passed; the RabbitMQ publish-before-ack cases also ran and passed. This run verifies MCD-007's provider removal at its merge; it does not close AV-002's general stale-holder/fencing risk.

## Review metadata

- Package ID: `Naravel.Cache.Memcached` (explicitly declared).
- Source project: `src/Naravel.Cache.Memcached/Naravel.Cache.Memcached.csproj`.
- Source-review baseline commit: `a69e0becca197ee8dc14d2a576b45dd763263833` (`main`); post-Revert second-pass revalidation: `44e957ca3db6d9f15665fc8fa070f70522c163c9`.
- Review date: 2026-11-08.
- Reviewer mode: principal-architect source review; independent fresh-session review NOT RUN.
- Status: REVIEWED WITH FINDINGS (source inspection only; runtime verification pending).
- Files inspected: all files under `src/Naravel.Cache.Memcached/`; package project file and shipped/unshipped API baselines; central package versions; `MemcachedProviderTests`, shared Cache store contract, Cache store/lock tests, Cache registration tests and real-server serializer tests; `ICacheStore`, Memory and Redis store implementations; Cache guide, NuGet README and PDR-007.
- Dependency verification: the exact pinned `EnyimMemcachedCore 3.5.2` tag was inspected, including its public client API, options defaults, generic get result, store result path and binary mutation result path.
- Verification performed: DI/server-pool configuration flow; typed serialization and counter conversion; read/write result handling; cancellation flow; historical lock acquire/release; cross-provider counter contract; test-double and service-gated coverage.
- Verification NOT RUN: `dotnet restore`, `dotnet build`, `dotnet test`, live Memcached integration, CI, mutation testing, overflow/null/failure/cancellation reproductions, and independent review.

## Executive assessment

- Overall risk: **High (P1)** until AV-001 and AV-002 are remediated; AV-003 through AV-005, AV-007 and AV-008 are mandatory P2 architecture work (AV-006 was superseded by an owner decision).
- Architectural fit: The adapter is thin, but four previously accepted PDR-007 constraints are vetoed as final architecture: cluster-wide flush, non-atomic lock release, a single global server pool, and blocking counter I/O scheduled on the ThreadPool. They describe current implementation behaviour; they are not accepted target-state guarantees.
- Strengths: per-store key prefixes are applied consistently; configured Memcached stores share one normalized server pool and mismatched pools are rejected; TTL counter creation uses atomic add followed by atomic increment with the same TTL in the expiry race; the provider keeps numeric values as invariant decimal text for server-side arithmetic; the documented flush and lock limitations match the code.
- Summary: Ten issues are now tracked. In addition to the five provider correctness gaps, the package can flush the entire shared cluster through a store-level method, (historically) expose a lock that could release a new owner's lock in a read/delete race, forces all named stores onto one server pool, schedules blocking counter network calls on ThreadPool workers, and has a positive-TTL expiry-boundary risk from whole-second deadline truncation. The first two are P1 isolation/concurrency vetoes; the remaining architecture vetoes are mandatory before final production acceptance.

## Package and dependency map

- Public package contract: `MemcachedCacheStore` and `MemcachedCacheServiceCollectionExtensions.AddNaravelMemcachedCache`; the lock provider was removed under AD-023 (PR #343 merge `6f565914c710c90d6383b055034a17cc7361de08`; main CI run #45874555721 on that merge succeeded).
- Package metadata: explicit `PackageId=Naravel.Cache.Memcached`; `PackageReadmeFile=README.md`; the packed README is `docs/nuget/Naravel.Cache.Memcached.md`; description and package tags are present. The target framework is inherited from shared build properties.
- Project references: `Naravel.Cache`.
- Direct package references: `Microsoft.Extensions.Configuration.Abstractions`, `Microsoft.Extensions.DependencyInjection.Abstractions`, `EnyimMemcachedCore`, `MessagePack` and `Newtonsoft.Json`.
- Central versions: `EnyimMemcachedCore 3.5.2`, `MessagePack 3.1.12`, `Newtonsoft.Json 13.0.4`, and Microsoft.Extensions abstractions `10.0.14`. The repository pins MessagePack directly for the Enyim serialization dependency; the package comment requires the real-server serializer round-trip tests when changing that pin.
- Registration: `AddNaravelMemcachedCache` identifies configured stores using the Memcached driver, normalizes and compares server lists, rejects an empty or different server pool, registers one shared Enyim client and registers named cache-store adapters only; no lock driver is registered.
- Resource/configuration model: all configured stores share one Enyim client and its server pool. A different normalized server list is rejected; topology changes require a host restart. Store-level values can continue to reload through Foundation.
- Public API baseline: current shipped entries declare the cache store and registration extension only; the lock entries were removed under AD-023 in PR #343 (merge `6f565914c710c90d6383b055034a17cc7361de08`; main CI run #45874555721 on that merge succeeded). `PublicAPI.Unshipped.txt` contains only the nullable header.

## Second-pass architecture revalidation — 2026-11-08

- Revalidation baseline: `main` at `44e957ca3db6d9f15665fc8fa070f70522c163c9`, after PR #243 reverted PR #241.
- Revalidation method: targeted source-level reinspection of the previously cited implementation paths against the current `main`; the earlier package-specific source baselines remain recorded above.
- Follow-up of 2026-11-18: MCD-006 (AV-001) was fixed after this revalidation by PR #305 and is VERIFIED CLOSED. The sections below keep the review as it was written, and the one that the fix changed says so.
- Outcome (as written on 2026-11-08): MCD-001 through MCD-010 remain supported by the cited source/dependency paths and remain OPEN. MCD-011 is added below for explicit zero-TTL handling.
- Verification NOT RUN in this pass: .NET restore/build/test, live provider integration, concurrency stress reproduction, mutation testing, and independent reviewer assessment. Source-level confirmation is not presented as runtime reproduction.
- No runtime code, tests, dependencies, public API, or roadmap stage was changed by this revalidation.

## Findings

### [P2] MCD-001 — Generic value-type cache misses can be reported as hits

- Remediation state: OPEN.
- Evidence status: CONFIRMED BY SOURCE; live-provider reproduction NOT RUN.
- Evidence: `src/Naravel.Cache.Memcached/MemcachedCacheStore.cs:62-63` returns based on `result.HasValue` without checking `result.Success`. In the pinned [Enyim v3.5.2 generic get result](https://github.com/cnblogs/EnyimMemcachedCore/blob/v3.5.2/src/Enyim.Caching/Memcached/Results/GetOperationResult%601.cs), `HasValue` is implemented as `Value != null`, while `Value` is the generic `T`. For a non-nullable value type, a failed/missing result leaves `Value` at `default(T)`, which is not null. Enyim's operation result separately exposes `Success`.
- Affected contract: `ICacheStore.TryGetAsync<T>` for types that take the generic Enyim read path rather than the provider's integral/text conversion paths.
- User impact: a genuinely absent key can be returned as `Found=true` with `false`, `0`, `DateTime.MinValue`, or another default value. Callers such as cache-aside/remember flows may treat the default as a cached value and skip recomputation.
- Trigger / failure scenario: call `TryGetAsync<bool>("missing")`, `TryGetAsync<double>("missing")`, `TryGetAsync<DateTime>("missing")`, or use an enum/custom struct key that has never been stored. These types fall through to `_client.GetAsync<T>`; the Enyim generic result's `HasValue` check is true for its default value.
- Scope note: the provider avoids this exact generic path for the integral types listed by `TryGetIntegralType` and for Guid/DateTimeOffset/decimal handled by `TryGetTextType`. The finding applies to other non-nullable value types and any additional value type that uses the generic path.
- Why existing tests do not catch it: the real-server serializer tests read each value only after writing it. Their missing-key assertion is for `string`, a reference type. The `DispatchProxy` test result explicitly sets `HasValue` and therefore does not reproduce Enyim's `Value != null` implementation for value types.
- Recommended correction: do not infer presence from `HasValue` alone. Inspect Enyim's success/status/exception metadata and distinguish a true not-found response from an operation failure; map only a genuine miss to `Found=false`, and surface backend failures instead of returning a default value.
- Regression tests required: missing-key tests for bool, float/double, DateTime, enum and a custom struct; existing-key tests for the same set; a failed-read test that proves backend failure is not silently converted into a miss.
- Public API / PDR / release impact: implementation correction; no public API change expected.

### [P2] MCD-002 — Failed writes and lock acquisition can be reported as success or contention

- Remediation state: OPEN.
- Evidence status: CONFIRMED BY SOURCE; failure-result integration test NOT RUN.
- Evidence: `src/Naravel.Cache.Memcached/MemcachedCacheStore.cs:67-75` awaits `_client.SetAsync(...)` but discards its returned `bool`. The pinned [Enyim v3.5.2 client](https://github.com/cnblogs/EnyimMemcachedCore/blob/v3.5.2/src/Enyim.Caching/MemcachedClient.cs) implements `StoreAsync` by returning the operation result's `Success`; its `PerformStoreAsync` returns a failed result for a null value and for serialization failure rather than turning those result states into a successful write. `src/Naravel.Cache.Memcached/MemcachedLock.cs:23-30` similarly interprets every `AddAsync=false` as ordinary lock contention and returns `null`.
- Affected contract: `ICacheStore.SetAsync` and `ICacheLock.AcquireAsync`.
- User impact: the Cache abstraction's `SetAsync` returns a completed `Task` even when Enyim reports that the value was not stored. The caller cannot distinguish a successful write from an unsuccessful operation. For locks, a failed `AddAsync` operation is exposed as “lock not acquired”, which is indistinguishable from another owner holding the lock. This can turn backend/operation errors into a false lock-contention path.
- Trigger / failure scenario: pass a null reference value to `SetAsync`. Enyim's `PerformStoreAsync` explicitly returns a failed result for null; `StoreAsync` therefore returns `false`; the adapter discards it and completes normally. A failed Add operation on the lock path is similarly returned as `null`, just like a genuinely occupied lock.
- Why existing tests do not catch it: `MemcachedProviderTests.MemcachedClientProxy` hardcodes `SetAsync` to `Task.FromResult(true)`; its `AddAsync` fake has one boolean used only to model the normal add/duplicate race. There is no test for a failed Enyim store result or the distinction between lock contention and backend failure.
- Recommended correction: never discard the Enyim store result. Convert unsuccessful writes into a visible failure consistent with the Cache abstraction and its documented backend-error behavior. For lock acquisition, preserve a distinction between “key already exists” and an actual failed operation; if Enyim's boolean API cannot express that distinction, use a failure-aware operation path or revise the adapter/dependency boundary rather than treating every `false` as contention.
- Regression tests required: a Set operation returning `false` must not complete as a successful write; a serializer failure must be visible; an actual existing lock must still return `null`; an operation-level/backend failure must not be reported as normal contention.
- Public API / PDR / release impact: no public API change is necessarily required, but the failure behavior should be checked against `docs/en/cache.md:347`, which says backend errors are surfaced unchanged.

### [P2] MCD-003 — Unsigned Memcached counter semantics corrupt the signed `long` contract

- Remediation state: CLOSED FOR 0.4.0 BY OWNER SCOPE DECISION (2026-12-07); counter operations are unsupported on Memcached.
- Evidence status: CONFIRMED BY SOURCE AND PROTOCOL; boundary reproduction NOT RUN.
- Evidence: `src/Naravel.Cache/Abstractions/ICacheStore.cs:22-29` defines counter amounts and results as signed `long`. `src/Naravel.Cache.Memcached/MemcachedCacheStore.cs:99,112,122` casts Enyim's `ulong` mutation results to `long` without a range check. The pinned [Enyim v3.5.2 interface](https://github.com/cnblogs/EnyimMemcachedCore/blob/v3.5.2/src/Enyim.Caching/IMemcachedClient.cs) exposes increment/decrement values and results as `ulong`; its [mutation implementation](https://github.com/cnblogs/EnyimMemcachedCore/blob/v3.5.2/src/Enyim.Caching/MemcachedClient.cs) returns the mutation result's `Value` even when the operation result is failed. The [Memcached protocol](https://github.com/memcached/memcached/blob/master/doc/protocol.txt) defines arithmetic values as unsigned 64-bit integers, with increment overflow wrapping and decrement underflow clamped to zero.
- Affected contract: `ICacheStore.IncrementAsync` and `DecrementAsync`, including reading values written through `SetAsync<long>`.
- User impact: if a stored counter is `long.MaxValue`, incrementing by one produces the unsigned value `9223372036854775808`; the unchecked cast returns `long.MinValue` while the server retains the larger positive number. A later `TryGetAsync<long>` attempts to convert that decimal text to `Int64` and overflows. Negative signed values can also be stored as decimal text by `SetAsync<long>`, but Memcached arithmetic expects an unsigned decimal value; Enyim's failed mutation result leaves its numeric result at the default zero, which the adapter returns as if it were the new count. Decrementing below zero is clamped by Memcached, unlike the Memory provider's signed subtraction.
- Trigger / failure scenario: set a counter to `long.MaxValue` and increment by one; separately, set a counter to `-1` and increment by one. The first returns a wrapped negative `long` while leaving an out-of-range server value; the second can return zero even though the stored negative text was not successfully mutated.
- Why existing tests do not catch it: the shared contract tests only increment a positive `long` value from 41 to 42 and perform positive first-create increments. They do not test negative values, `long.MaxValue`, overflow, decrement underflow, or failed mutation status. The provider proxy returns the default value passed to `Increment`, so it does not model unsigned server arithmetic or Enyim's failed-result behavior.
- Recommended correction: define and enforce an explicit signed-counter contract for Memcached. Do not cast arbitrary `ulong` results to `long`; prevent or surface values outside the signed range, propagate mutation failures rather than returning the default zero, and obtain an owner decision on whether Memcached's zero-floor decrement behavior is an accepted provider-specific limitation or must be normalized. Do not silently change the cross-provider contract.
- Regression tests required: `long.MaxValue + 1` must fail explicitly without returning a wrapped value; negative stored counters must produce an explicit, documented outcome; failed server mutation must not return zero as success; decrement below zero must have a tested and owner-approved contract.
- Public API / PDR / release impact: likely implementation and documentation/PDR clarification; no public API change is assumed. The signed-range and underflow behavior needs an owner decision before remediation.

The owner later chose to remove Memcached counter support for 0.4.0 instead of implementing this counter contract on Aerx. Both increment overloads and decrement now throw before client I/O; old untyped counter entries read as missing. Memory and Redis continue to implement the signed counter contract. See the MCD-003 amendment in [OWNER-DECISIONS.md](../OWNER-DECISIONS.md) and the release rationale in [PDR-027](../../pdr/en/PDR-027-architecture-hardening.md).

### [P2] MCD-004 — Cancellation after asynchronous I/O starts does not cancel the caller's wait

- Remediation state: OPEN.
- Evidence status: CONFIRMED BY SOURCE AND TEST COVERAGE REVIEW.
- Evidence: `src/Naravel.Cache.Memcached/MemcachedCacheStore.cs:35-90,126-130` checks the token before issuing the operation, then awaits Enyim tasks without a cancellable wait. `src/Naravel.Cache.Memcached/MemcachedLock.cs:23-43` has the same pattern. The pinned [Enyim v3.5.2 client interface](https://github.com/cnblogs/EnyimMemcachedCore/blob/v3.5.2/src/Enyim.Caching/IMemcachedClient.cs) exposes the relevant asynchronous methods without a `CancellationToken` parameter.
- Affected contract: asynchronous cache reads/writes/removes/exists/flush when cancellation occurs after the Enyim operation has started. The lock-provider portion is no longer applicable after AD-023.
- User impact: after request cancellation, the provider's returned task can remain pending until Enyim completes or its network timeout expires. This retains the caller's wait and resources beyond the point at which the request has abandoned the operation.
- Scope distinction: the synchronous counter commands scheduled with `Task.Run` are excluded from this finding. PDR-007 line 61 and the Cache guide explicitly document that cancellation can prevent queued counter work but cannot interrupt a counter command once it has started. This finding concerns Enyim's asynchronous I/O calls.
- Why existing tests do not catch it: provider proxy tasks complete immediately. The shared cancellation test inspected in `CacheStoreTests` covers pre-cancelled behavior, not cancellation after a Memcached I/O task has been issued. No pending-`TaskCompletionSource` test was found for the provider or its lock.
- Recommended correction: where consistent with the approved Cache contract, make the caller's wait cancellable (for example, by applying `WaitAsync(cancellationToken)` to the Enyim task). Document that this does not cancel or roll back a command already sent to Memcached; its remote side effect may still complete after the caller receives `OperationCanceledException`.
- Regression tests required: hold Enyim Get/Set/Remove/Add/Flush tasks pending in a proxy, cancel after dispatch, and assert that the provider task promptly throws `OperationCanceledException`; separately complete the underlying task afterwards to verify no false claim that the remote command was rolled back.
- Public API / PDR / release impact: no public API change required; clarify caller-wait versus remote-command cancellation semantics in the provider documentation.

### [P3] MCD-005 — Null nullable-integral values are stored as empty text and cannot be read

- Remediation state: OPEN.
- Evidence status: CONFIRMED BY SOURCE; reproduction NOT RUN.
- Evidence: `src/Naravel.Cache.Memcached/MemcachedCacheStore.cs:70-74` selects the integral-text branch based on `typeof(T)` even when `value` is null; `Convert.ToString(null, CultureInfo.InvariantCulture)` yields an empty string. The read path at lines 39-45 then passes that empty text to `Convert.ChangeType` for the underlying integral type.
- Affected contract: `SetAsync<int?>`, `SetAsync<long?>` and the other nullable integral types recognized by `TryGetIntegralType`, when the supplied value is null.
- User impact: the null is persisted as an empty string rather than represented as null. Reading the key as the same nullable integral type throws `FormatException` instead of returning `Found=true, Value=null` or an explicit unsupported-value error.
- Trigger / failure scenario: call `SetAsync<int?>("optional", null, ttl)`, then `TryGetAsync<int?>("optional")`. The read sees a hit containing empty text and attempts to parse it as `Int32`.
- Why existing tests do not catch it: the real-server serializer round-trip suite covers non-null integral values and does not test nullable integral nulls. The shared contract also does not include null values.
- Recommended correction: only encode integral values as decimal text when the value is non-null. Define a representation for null that the Memcached transcoder can round-trip, or reject it explicitly and consistently rather than storing a value that the read path cannot parse.
- Regression tests required: nullable int/long null round-trip; non-null nullable integral round-trip; verify the empty string remains a distinct valid string value and is not confused with a null numeric value.
- Public API / PDR / release impact: implementation correction and clarification of null-value support; no public API change assumed.

### [P1] MCD-006 — Store-level FlushAsync clears the entire shared Memcached cluster

- Remediation state: VERIFIED CLOSED — fixed on 2026-11-18 by PR #305 (merge `f1efc6f`) with option A of AD-003; CI [run 44296601517](https://github.com/km-arc/Naravel/actions/runs/44296601517) on the PR branch (head `08dee6a`) is green on Windows, macOS and Ubuntu and in the provider job, and CI [run 44298367304](https://github.com/km-arc/Naravel/actions/runs/44298367304) on `main` at the merge (`f1efc6f`) is green too. A scope or a store obtained through `CacheManager` was already refused on 2026-11-17 by PR #299.
- Resolution: `MemcachedCacheStore.FlushAsync` in `src/Naravel.Cache.Memcached/MemcachedCacheStore.cs` no longer calls `FlushAllAsync`. It throws `NotSupportedException`, naming the store and pointing to `Tags(...).FlushAsync()`, and removes nothing, so no flush of any Memcached store clears the shared cluster. `MemcachedProviderTests.Flush_is_refused_and_never_asks_the_cluster_to_flush_all` (a counting stand-in client) and `ScopedFlushMemcachedServerTests.The_raw_store_flush_is_refused_and_no_key_of_the_cluster_is_removed` (a real Memcached server in the provider job, two stores with different prefixes) are the regression tests. `PublicAPI` files are unchanged; the `ICacheStore.FlushAsync` documentation names the exception; the behaviour change of a released 0.x package is in the `Fixed` entry of `CHANGELOG.md`. A separately named administrative flush is not provided and the Memcached epoch question is undecided. The independent review NOT RUN. The evidence below describes the baseline.
- Architecture disposition: VETO AV-001 — ordinary store/scope invalidation must never become a cluster-wide destructive operation.
- Evidence status: CONFIRMED BY SOURCE AND APPROVED-PDR TRACE.
- Evidence: src/Naravel.Cache.Memcached/MemcachedCacheStore.cs:126-130 directly calls _client.FlushAllAsync(). The pinned Enyim v3.5.2 implementation loops over every working node in its client pool when it executes FlushAllAsync (MemcachedClient.cs, FlushAllAsync); this is a pool-wide flush, not a prefix delete. All configured Naravel Memcached stores currently receive the same IMemcachedClient from one registration.
- Affected contract: ICacheStore.FlushAsync, including named stores and any ScopedCacheStore view that delegates to it.
- User impact: flushing one named cache store deletes entries belonging to every other store sharing the pool, including entries whose configured prefixes differ. Through ScopedCacheStore.FlushAsync, a tenant/user view can trigger the same cluster-wide deletion. This is a data-isolation violation, not merely a performance limitation.
- Trigger / failure scenario: configure two Memcached stores with different prefixes on the same server pool, write unrelated values through both, and call FlushAsync on one. The Enyim pool flush removes both. Calling it from one tenant scope can erase the other tenant's cache too.
- Why existing tests do not catch it: current provider tests only verify that the fake receives FlushAllAsync; there is no multi-store or multi-scope real-server assertion. The PDR and docs explicitly describe the destructive behaviour, which is why it was previously treated as an accepted limitation.
- Required correction: remove FlushAllAsync from the ordinary ICacheStore.FlushAsync path. Implement a namespace/scope-specific invalidation mechanism whose control state cannot be silently evicted/reset while old values remain reachable. If that guarantee cannot be provided for Memcached, fail explicitly with a capability error rather than deleting unrelated data. Cluster-wide flush, if retained at all, must be a separately named administrative operation with explicit cluster-level intent.
- Regression tests required: two named stores sharing one client; two scopes in one store; base-store values; flush one target and prove every out-of-scope value survives. Add an eviction/restart test for any generation/epoch mechanism to prove old values cannot reappear.
- Public API / PDR / release impact: PDR-007's accepted cluster-wide flush decision is vetoed. A public capability/exception or administrative API may be required; no silent semantic widening is acceptable.

### [P1] MCD-007 — Memcached lock release could delete a different owner's lock (VERIFIED CLOSED BY PROVIDER REMOVAL)

- Remediation state: VERIFIED CLOSED by provider removal under AD-023 / PDR-026 in PR #343, merge `6f56591`; main CI run [#45874555721](https://github.com/km-arc/Naravel/actions/runs/45874555721) was green, including `CacheManagerIntegrationTests.Redis_and_memcached_provider_registration_adds_configured_names_without_connecting` in the Cache provider job.
- Architecture disposition: VETO AV-002 — a distributed lock must not release a lock that belongs to another owner.
- Evidence status: CONFIRMED BY SOURCE-LEVEL INTERLEAVING (historical `MemcachedLock` path now removed).
- Evidence: src/Naravel.Cache.Memcached/MemcachedLock.cs:39-43 performs GetValueAsync<string>, compares the token locally, then calls unconditional RemoveAsync. The token comparison and deletion are not one atomic server operation. PDR-007 line 54 and the Cache guide document this release race.
- Affected contract: ICacheLock.ReleaseAsync, and every critical section or cache-backed limiter that trusts this provider for mutual exclusion.
- User impact: an owner whose lease has expired can delete a later owner's lock. A third caller can then acquire a new lock while the later owner is still in its critical section, so two callers can execute concurrently despite using the same lock name.
- Trigger / failure scenario: owner A calls Release and reads token A; A's TTL expires; owner B acquires the same key with token B; A resumes and executes unconditional Remove; owner C can now acquire while B is still running.
- Why existing tests do not catch it: Memcached_lock_checks_token_before_removing_key tests only a mismatched token observed at the read; it does not interleave expiry/reacquisition between Get and Remove.
- Resolution (owner-approved AD-023 / PDR-026, PR #343 merge `6f56591`): the Memcached lock provider and its registration are removed. Memcached remains cache-only; there is no Memory or fixed-lease fallback. This withdraws the unsafe provider rather than claiming the protocol now has atomic token-conditioned release. The regression test and green main CI run above verify the removal.
- Regression tests required: deterministic barrier-based interleaving of A-read, A-expiry, B-acquire, A-remove; prove B remains held and C cannot acquire. Also test stale owner release after expiry and reacquisition against a real Memcached service.
- Public API / PDR / release impact: PDR-007's explicit acceptance of non-atomic release is vetoed. The package must not claim reliable distributed locking while this race remains.

### [P2] MCD-008 — All named Memcached stores are forced onto one server pool

- Remediation state: OPEN.
- Architecture disposition: VETO AV-005 — named stores must be independently placeable/scalable when their isolation or load profile requires it.
- Evidence status: CONFIRMED BY SOURCE.
- Evidence: src/Naravel.Cache.Memcached/MemcachedCacheServiceCollectionExtensions.cs:26-50 compares every configured Memcached store's normalized server list and throws if any differs; lines 52-59 register one Enyim client and inject it into every store/lock factory.
- Affected contract: Cache:Stores:<name>:Servers for multiple named Memcached stores.
- User impact: independent workloads cannot be placed on separate Memcached clusters for capacity, noisy-neighbour isolation, failure-domain separation, regional placement, or staged migration. One pool outage or topology change affects every configured Memcached store.
- Trigger / failure scenario: configure a sessions store on cluster A and a catalog store on cluster B. Registration fails, even though CacheManager exposes named stores.
- Why existing tests do not catch it: the integration tests intentionally assert that different server pools are rejected, matching the earlier PDR decision.
- Required correction: create/reuse one Enyim client per canonical normalized server-pool configuration. Stores with identical pool configurations should share a client; stores with different configurations must be allowed to use independent clients. Define disposal/reload ownership so each client is disposed exactly once after all dependent stores are retired.
- Regression tests required: two different pools register and resolve independently; two stores with the same normalized pool share one client; reload of one pool retires only that pool; disposal occurs exactly once; one pool outage does not prevent the other store from operating.
- Public API / PDR / release impact: PDR-007's single-global-pool constraint is vetoed. Configuration shape can remain the same; implementation and lifetime ownership need redesign.

### [P2] MCD-009 — Synchronous Memcached counter I/O is queued onto the shared ThreadPool

- Remediation state: OPEN.
- Architecture disposition: VETO AV-004 — asynchronous cache APIs must not consume a blocked worker thread for network I/O.
- Evidence status: CONFIRMED BY SOURCE; saturation impact NOT LOAD-TESTED.
- Evidence: src/Naravel.Cache.Memcached/MemcachedCacheStore.cs:93-123 wraps synchronous _client.Increment and _client.Decrement calls in Task.Run. The pinned Enyim v3.5.2 IMemcachedClient exposes these arithmetic methods synchronously; its public interface has no asynchronous increment/decrement overload.
- Affected contract: both ICacheStore.IncrementAsync methods and DecrementAsync, particularly hot counters such as shared rate-limit buckets.
- User impact: each in-flight counter operation occupies a ThreadPool worker while the socket operation waits. Under concurrent high-volume rate limiting or slow Memcached nodes, blocked workers can accumulate and delay unrelated continuations, timers, request work and other async operations. Task.Run moves the blocking call; it does not make the network operation asynchronous or provide backpressure.
- Why existing tests do not catch it: tests prove positive counter values and concurrency correctness but do not measure blocked worker count, queue growth, or ThreadPool starvation under slow-server conditions.
- Required correction: expose/use a genuinely asynchronous Memcached arithmetic operation (through an upstream/client upgrade, a maintained adapter/fork, or a protocol-level async implementation). A bounded queue can protect resource usage during migration, but an unbounded per-call Task.Run is not an acceptable final design.
- Regression tests required: slow-server concurrency test with bounded worker usage and bounded queueing; cancellation while queued; prove normal application tasks remain schedulable during counter load; verify counter atomicity and first-write TTL after the async implementation.
- Public API / PDR / release impact: PDR-007's ThreadPool workaround is vetoed as a final architecture. The provider's async public surface should remain truly non-blocking.

### [P2] MCD-010 — Whole-second expiry conversion can expire positive TTLs early

- Remediation state: VERIFIED CLOSED for positive `SetAsync` TTLs (AV-008).
- Architecture disposition: VETO AV-008 — a positive TTL must never be translated into permanent storage.
- Historical diagnosis: this finding was originally recorded against Enyim 3.5.2, where positive sub-second durations could truncate to protocol expiry `0` (no expiry). That diagnosis is obsolete after the provider moved to Aerx; Memcached counter operations are unsupported and are not part of this fix.
- Current evidence: Aerx 3.4.4 converts `(UtcNow + expiration)` to Unix seconds with truncation. The 1-ms failure in CI run [#48981013402](https://github.com/km-arc/Naravel/actions/runs/48981013402) was inconclusive because the invocation took 33 ms. A later real-server diagnostic in run [#49096510979](https://github.com/km-arc/Naravel/actions/runs/49096510979) recorded server time advancing to the next Unix second while client time was still before the requested deadline. A raw one-second relative-expiry probe then failed after 904 ms in run [#49097742644](https://github.com/km-arc/Naravel/actions/runs/49097742644), showing that relative rounding without a safety second is insufficient.
- Affected contract: `SetAsync(key, value, ttl)` for positive TTL values.
- User impact: truncation can expire a value before its requested deadline, including before an immediate client read near a second boundary.
- Correction: `MemcachedExpirationCalculator` applies a one-second safety margin to positive `SetAsync` TTLs: `ceil(TTL) + 1` relative seconds below the 30-day protocol boundary, and a rounded-up absolute Unix deadline plus the safety second at or above it. This can extend storage by up to almost two seconds. Zero/negative TTL still removes the value; null still means no expiry. Counters remain out of scope and unsupported under MCD-003.
- Regression tests: `Positive_ttl_ceil_adds_a_safety_second_to_relative_expiry`, `Relative_expiration_switches_to_absolute_before_the_30_day_protocol_limit`, `Expirations_outside_the_memcached_protocol_range_fail_explicitly`, and `Null_and_unbounded_expirations_remain_unexpired` cover deterministic arithmetic and range errors. `Registered_memcached_expiration_calculator_uses_the_host_time_provider` and `Alternate_topology_expiration_calculator_uses_the_registry_time_provider` verify both DI paths. `Real_server_subsecond_expiry_boundaries_round_up_and_expire` and `Real_server_relative_one_second_expiry_survives_nine_tenths_of_a_second` now exercise production `SetAsync` and check server TTL plus survival/eventual expiry. The local Cache suite passed, but both live Memcached tests were skipped because `NARAVEL_TEST_MEMCACHED` is unset; repeated CI runs remain required.
- Public API / PDR / release impact: no public API or shared-contract change; provider-specific granularity and the possible almost-two-second extension are documented. Two live provider CI attempts passed the final policy on PR #388 commit `6021ec5`.

### [OBS — OWNER DECISION] MCD-011 — Explicit zero-TTL semantics are not defined consistently

- Remediation state: VERIFIED CLOSED — the owner chose option A on 2026-11-21 (AD-001); fixed by PR #319 (merge `aa01b45`, 2026-11-21); full CI [run 44899803013](https://github.com/km-arc/Naravel/actions/runs/44899803013) on PR #319 (head `bf87230`) and [run 44900115376](https://github.com/km-arc/Naravel/actions/runs/44900115376) on `main` at the merge.
- Resolution: an explicit zero or negative TTL now means the value is already expired, in the Memory, Redis and Memcached stores and in `CacheFake`: nothing is stored and any value under the key is removed. The Memcached store never sends a Set for such a value, so zero can no longer reach the protocol as no expiry; `null` still never expires. The shared store contract checks zero, a negative value, `null` and a value that was there before. In the provider integration job of the PR run it ran against real Redis and Memcached servers and the cache test project passed with no failure and none skipped; the log lists no test names, so this is read from the passing project, not from the names. Two server-free tests, with a Redis proxy and a Memcached proxy, show that no Set is sent. Not covered: how the old Memory and Redis code behaved with an explicit zero (not run), callers outside this repository that pass an explicit zero to Memcached, the independent review and the mutation testing.
- Architecture disposition (as written on 2026-11-08): not vetoed; the public contract is ambiguous and requires the owner's choice before assigning a defect severity or prescribing a fix.
- Evidence status: CONFIRMED SOURCE BEHAVIOR; cross-provider semantic contract NOT FULLY SPECIFIED; live-server reproduction NOT RUN.
- Evidence: `src/Naravel.Cache.Memcached/MemcachedCacheStore.cs` passes `ttl ?? TimeSpan.Zero` to Enyim, so an explicit `TimeSpan.Zero` is indistinguishable from `null` at the adapter boundary. In pinned EnyimMemcachedCore 3.5.2, a zero relative expiration is encoded as Memcached expiration `0`, which means no expiry. `src/Naravel.Cache/Testing/CacheFake.cs` rejects an explicitly supplied TTL less than or equal to zero. `ICacheStore.SetAsync` XML documentation says the TTL is optional but does not define the explicit-zero case. The maintained guide identifies `null` as no expiry but does not state whether zero means immediate expiry or invalid input.
- Affected contract: `ICacheStore.SetAsync<T>(key, value, ttl)` when `ttl == TimeSpan.Zero`.
- User impact: the same call can have backend-dependent meaning; on Memcached it can create a non-expiring value, while the test fake rejects it. An application may therefore pass tests with `CacheFake` but behave differently when it uses Memcached.
- Trigger / failure scenario: call `SetAsync("short", value, TimeSpan.Zero)`. The Memcached adapter forwards zero to Enyim, which encodes protocol expiry zero; the test fake throws `ArgumentOutOfRangeException`.
- Why existing tests do not catch it: the shared cache store contract uses positive whole-second TTLs and does not exercise `SetAsync` with explicit zero. The fake-specific tests do not compare zero-TTL semantics with provider implementations.
- Owner decision required: choose whether an explicit zero TTL means (a) immediate expiry on every provider, or (b) invalid input rejected consistently on every provider. The recommendation is **(b)** because `null` already expresses no expiry, the fake and TTL-counter API reject non-positive TTLs, and it avoids silently turning a zero-duration request into permanent Memcached storage. This recommendation is not implemented or treated as approved until the owner confirms it.
- Required proof after the decision: shared store-contract tests across Memory, Redis, Memcached and CacheFake; a Memcached test proving explicit zero cannot map to protocol no-expiry; a separate assertion that `null` remains non-expiring.
- Public API / PDR / release impact: clarification of existing `SetAsync` semantics; obtain owner approval before changing observable provider behavior.

## Test assessment

- Existing tests inspected: `MemcachedProviderTests`; shared `CacheStoreContractTests`; `MemcachedSerializerRoundTripTests`; `CacheStoreTests`; `CacheLockTests`; `CacheManagerIntegrationTests`.
- Positive-path provider tests: key prefix and typed value handling; null TTL maps to Memcached no-expiry; TTL counter first creation; TTL retained if the key expires between add and increment. The historical wrong-lock-token test was removed with `MemcachedLock`.
- Shared live-provider contract: checks a string round trip, existence/removal, positive `long` increment, concurrent positive increments and first-write-only TTL. It does not exercise decrement or signed/overflow boundaries.
- Real-server serialization tests: cover int, long, double, bool, Guid, DateTime, DateTimeOffset, decimal, byte arrays, string arrays and a POCO with collections. These cover successful retrieval after Set, not value-type misses or nullable-integral nulls.
- Service gating: real Memcached tests require `NARAVEL_TEST_MEMCACHED`; the Cache guide states that CI runs the provider tests against a Memcached service container. The CI/test run was not independently queried or executed as part of this source review.
- Missing regression coverage: the gaps in MCD-001 through MCD-005 plus namespace-safe store/scope flush, the stale-owner lock interleaving, multiple independent server pools, bounded ThreadPool use under slow counter I/O, and sub-second TTL expiry.
- Tests actually run: none.
- Tests NOT RUN: Memcached provider tests, live `NARAVEL_TEST_MEMCACHED` suite, Cache test project, full solution build/test, roadmap checks, package consumer smoke, mutation testing, and independent review.

## Documentation and packaging assessment

- Package metadata and packed README path match the project file. The package is an opt-in Cache provider and depends on `Naravel.Cache`.
- The package documentation and Cache guide accurately describe current behaviour: ttl null means no expiry; all stores share one server pool; FlushAsync flushes the entire cluster; lock release is not atomic; and counter calls are synchronous.
- These constraints were historically approved in PDR-007 but are now explicitly vetoed as target architecture: AV-001 (cluster-wide flush), AV-002 (lock release), AV-004 (blocking counter I/O), and AV-005 (single server pool). Their documentation does not make them safe or acceptable for the final system.
- Enyim's sub-second TTL conversion is not documented; MCD-010 requires provider documentation and tests to state the actual supported precision.
- The guide's generic cancellation/error statements do not explain the post-dispatch cancellation behavior or the result-loss paths in MCD-001/MCD-002.
- No PDR statement defines how the signed `long` Cache counter contract maps to Memcached's unsigned 64-bit arithmetic, especially overflow, negative stored values and decrement underflow.
- No documentation statement defines whether nullable integral null values are supported for this provider.

## Risk summary and next action

- P0: none established.
- P1: MCD-006 (AV-001), VERIFIED CLOSED by PR #305; MCD-007, VERIFIED CLOSED by provider removal under AD-023 / PDR-026 in PR #343 (merge `6f56591`; main CI run #45874555721). AV-002 remains open for the general stale-holder/fencing risk, not for a Memcached lock provider.
- P2: MCD-001, MCD-002, MCD-003, MCD-004, MCD-008, MCD-009 and MCD-010 (AV-004, AV-005 and AV-008).
- P3: MCD-005.
- OBS: no separate observation added; the Memcached decrement-underflow difference is recorded as an owner decision within MCD-003.
- Recommended next task: resolve MCD-008 through MCD-010 alongside MCD-001 through MCD-005. MCD-007 is closed by provider removal, not by an atomic-release implementation. No runtime code, tests or dependencies were changed by this audit.


Owner decisions still pending for the Cache family are tracked in [OWNER-DECISIONS.md](../OWNER-DECISIONS.md); MCD-011 was decided by the owner on 2026-11-21 (AD-001, option A) and is closed, see its block.

## Plain-language explanation

The Memcached findings below are based on the adapter source and, where stated, the pinned Enyim 3.5.2 source or Memcached protocol. They are not claims that a live Memcached server reproduced every case.

### MCD-001 — A missing value of some value types can look like a cache hit

- **In everyday words:** For certain types such as `bool` or `DateTime`, the adapter checks whether a result contains a value, but the library's default value can make that check look successful even when the key is missing.
- **A realistic example:** The key `missing` has never been written. `TryGetAsync<bool>` may report `Found=true` with `false` instead of reporting a miss.
- **What we checked:** `src/Naravel.Cache.Memcached/MemcachedCacheStore.cs`, around lines 62–63, and the pinned Enyim 3.5.2 `GetOperationResult<T>` source, where `HasValue` checks `Value != null` while success is reported separately.
- **Why that proves the risk:** A non-nullable value type always has a default value such as false or zero, so checking that value alone does not prove that Memcached found the key.
- **What is not yet proven here:** The library implementation supports the conclusion, but a live-server missing-key test for these types was not run.
- **Safe outcome and proof:** Only a real not-found response should become `Found=false`; backend failures must remain visible. Test missing and existing bool, floating-point, DateTime, enum and custom-struct values, plus a failed read.

### MCD-002 — A failed write or failed lock command can be reported as normal success or ordinary contention

- **In everyday words:** The adapter ignores the result of a Memcached write. It also treats every unsuccessful lock-add as “someone else owns the lock,” even when the operation itself failed.
- **A realistic example:** A value cannot be stored because serialization failed. `SetAsync` still completes normally. Or a lock-add fails because of a server problem and the caller is told only that the lock was busy.
- **What we checked:** `MemcachedCacheStore.SetAsync` around lines 67–75 discards the returned boolean; `MemcachedLock.AcquireAsync` around lines 23–30 maps every `AddAsync=false` to no lock. The pinned Enyim code returns the operation's success status.
- **Why that proves the risk:** The adapter drops the information needed to distinguish a successful write from a failed write, and a genuine lock conflict from an operation error.
- **What is not yet proven here:** The adapter path is confirmed by source and dependency inspection. The report did not run a failure-result integration test.
- **Safe outcome and proof:** Failed writes and actual backend errors must be visible; a real existing lock may still be reported as contention. Test `SetAsync=false`, serializer failure, duplicate lock and failed lock operation separately.

### MCD-003 — Memcached's unsigned counters do not always fit the Cache package's signed number contract

- **In everyday words:** Cache exposes counters as signed `long` values, but Memcached arithmetic uses unsigned numbers. The adapter casts between them without checking the range.
- **A realistic example:** A counter at `long.MaxValue` is increased by one. The server can hold a value larger than `long` can represent, while the adapter returns a wrapped negative number.
- **What we checked:** The signed contract in `ICacheStore.cs`, the casts in `MemcachedCacheStore.cs` around lines 99, 112 and 122, and the pinned Enyim interface and Memcached arithmetic protocol.
- **Why that proves the risk:** The unsigned result can exceed the signed range, and an unchecked cast cannot represent that value correctly. The protocol also treats decrement below zero differently from signed subtraction.
- **What is not yet proven here:** The source and protocol establish the mismatch; the boundary cases were not reproduced against a live server.
- **Safe outcome and proof:** Never return a wrapped number or a default zero after a failed mutation. Define how negative values, overflow and decrement below zero behave. Test `long.MaxValue + 1`, negative stored values, failed mutations and underflow; obtain owner approval for any cross-provider behavior difference.

### MCD-004 — Cancelling after Memcached I/O starts does not stop the caller's wait

- **In everyday words:** The token is checked before sending a request. Once Enyim starts the network operation, the adapter waits for it even if the caller cancels.
- **A realistic example:** A web request is cancelled while a cache read is waiting on Memcached. The application still waits until the client returns or times out.
- **What we checked:** `MemcachedCacheStore.cs` around lines 35–90 and 126–130, `MemcachedLock.cs` around lines 23–43, and the Enyim 3.5.2 interface, whose relevant async methods do not accept a cancellation token.
- **Why that proves the gap:** The adapter awaits those tasks without a cancellable caller wait.
- **What is not yet proven here:** No pending-task cancellation test was run. This does not mean an already-sent Memcached command can be undone.
- **Safe outcome and proof:** The caller's wait should follow the approved cancellation contract, while documentation must say that the server may still complete a command already sent. Hold a fake Get/Set/Remove/Add/Flush task pending, cancel after it starts, and verify the caller stops waiting.

### MCD-005 — A null nullable-number value is saved as empty text and cannot be read back

- **In everyday words:** When a nullable number is null, the adapter stores an empty string. Later it tries to parse that empty string as a number and fails.
- **A realistic example:** Store `null` as `int?` under `optional`. Reading the same key can throw `FormatException` instead of returning a null value or a clear unsupported-value error.
- **What we checked:** `src/Naravel.Cache.Memcached/MemcachedCacheStore.cs`, around lines 70–74 on write and 39–45 on read.
- **Why that proves the risk:** The write path converts null to empty text, but the read path passes that text to numeric conversion.
- **What is not yet proven here:** This was confirmed by tracing the conversion code; no runtime round-trip test was run.
- **Safe outcome and proof:** Null must either round-trip correctly or be rejected clearly before it is stored. Test nullable int/long null and non-null values, and prove an actual empty string remains a different value.

### MCD-006 — Flushing one Memcached store clears the shared server pool

- **In everyday words:** The provider's flush operation tells Memcached to clear the whole client pool, not only this store's keys. A flush through one named store or tenant view can erase unrelated data.
- **A realistic example:** A sessions store and a catalogue store use the same Memcached pool. Flushing the sessions store also removes catalogue entries.
- **What we checked:** `src/Naravel.Cache.Memcached/MemcachedCacheStore.cs` around lines 126–130 calls `FlushAllAsync`; the pinned Enyim 3.5.2 implementation applies that operation to every working node in its pool. The report also traces the shared client registration.
- **Why that proves the risk:** The operation is pool-wide and does not filter by the Naravel store prefix.
- **What is not yet proven here:** The dependency source confirms the operation's scope; a live multi-store flush test was not run.
- **Safe outcome and proof:** Ordinary `ICacheStore.FlushAsync` must never clear data owned by another store or scope. Add a targeted invalidation method, or fail clearly if the provider cannot offer safe scoped cleanup. Keep any full-cluster flush as a separately named administrative action. Test two stores, two scopes and base-store values.
- **What changed afterwards:** On 2026-11-17 PR #299 stopped a tenant or user view, and a store obtained through `CacheManager`, from clearing the cluster: on Memcached their flush now throws `NotSupportedException`. On 2026-11-18 PR #305 made the same call on the raw Memcached driver throw as well, so nothing in this package clears the cluster any more. This finding is closed.

### MCD-007 — An expired lock owner can delete a newer owner's lock

- **In everyday words:** The provider checks the lock token and deletes the key in two separate steps. Another owner can take the lock between those steps, and the old owner can then delete the new owner's lock.
- **A realistic example:** A's lock expires after A reads its token. B acquires the same lock. A resumes and removes the key without checking B's token atomically. C can then acquire while B is still working.
- **What we checked:** `src/Naravel.Cache.Memcached/MemcachedLock.cs`, around lines 39–43, reads the token and later calls unconditional `RemoveAsync`. The current protocol/client path does not combine those actions into one token-checked delete.
- **Why that proves the risk:** The token comparison can become outdated before the separate delete is sent.
- **What is not yet proven here:** The interleaving is confirmed from source-level ordering; a deterministic two-owner live-server race was not run.
- **Safe outcome and proof:** An old owner must never release a lock acquired by someone else. Test A-read, A-expiry, B-acquire, A-remove and prove B remains protected. If the provider cannot guarantee atomic ownership checks, it must not be presented as a correctness-grade distributed lock.

### MCD-008 — All named Memcached stores are forced to use one server pool

- **In everyday words:** The registration code refuses to configure two named stores against different Memcached server groups. All stores share one client pool.
- **A realistic example:** The sessions cache should use cluster A and the product cache should use cluster B. Registration fails instead of allowing the two workloads to be separated.
- **What we checked:** `src/Naravel.Cache.Memcached/MemcachedCacheServiceCollectionExtensions.cs`, around lines 26–59, compares server lists and registers one shared client for all stores.
- **Why that proves the risk:** The implementation explicitly rejects different server lists and injects the same client into every store/lock factory.
- **What is not yet proven here:** The configuration restriction is visible in source and existing tests; no multi-cluster runtime failover test was run.
- **Safe outcome and proof:** Different named stores must be allowed to use different server pools, while stores with the same pool may share a client safely. Test independent registration, same-pool sharing, isolated reload/disposal and operation of one pool while the other is unavailable.

### MCD-009 — Counter calls block shared worker threads even though the API is asynchronous

- **In everyday words:** The async counter methods run synchronous network calls on `Task.Run`. This still blocks a worker thread while Memcached responds.
- **A realistic example:** Many requests update rate-limit counters while Memcached is slow. A large number of worker threads can become stuck waiting for the server, delaying unrelated application work.
- **What we checked:** `src/Naravel.Cache.Memcached/MemcachedCacheStore.cs`, around lines 93–123, wraps synchronous `Increment` / `Decrement` in `Task.Run`. The pinned Enyim interface exposes these methods synchronously.
- **Why that proves the risk:** Moving a synchronous network call to another thread does not make the call non-blocking; the worker remains occupied until the socket operation ends.
- **What is not yet proven here:** The source confirms the blocking design. Thread-pool starvation was not load-tested.
- **Safe outcome and proof:** Use a genuinely asynchronous arithmetic operation or a bounded design that does not consume an unbounded number of workers. Test slow-server concurrency and prove normal application tasks remain schedulable while counters are busy.

### MCD-010 — Whole-second expiry conversion can expire positive TTLs early

- **Confirmed root cause:** Aerx 3.4.4's default expiration calculator truncates absolute deadlines to whole Unix seconds. On the real server, Memcached time advanced to the next Unix second while client time was still before the requested deadline (CI run [#49096510979](https://github.com/km-arc/Naravel/actions/runs/49096510979)). A separate literal one-second relative-expiry probe disappeared after 904 ms (run [#49097742644](https://github.com/km-arc/Naravel/actions/runs/49097742644)), showing relative rounding alone is insufficient. The original 1-ms test failure after a 33-ms invocation (run [#48981013402](https://github.com/km-arc/Naravel/actions/runs/48981013402)) was not by itself proof of a defect.
- **Implemented policy:** `MemcachedExpirationCalculator` adds one safety second for positive `SetAsync` expirations. It uses `ceil(TTL) + 1` as a relative expiry below the 30-day protocol boundary and a rounded-up absolute deadline plus the safety second at or above the boundary. This may extend retention by up to almost two seconds. It does not alter Memory/Redis behavior or the shared cache contract. Counters are out of scope and remain unsupported under MCD-003.
- **Deterministic tests:** `Positive_ttl_ceil_adds_a_safety_second_to_relative_expiry`, `Relative_expiration_switches_to_absolute_before_the_30_day_protocol_limit`, and `Null_and_unbounded_expirations_remain_unexpired`.
- **Live evidence:** `Real_server_subsecond_expiry_boundaries_round_up_and_expire` and `Real_server_relative_one_second_expiry_survives_nine_tenths_of_a_second` passed in two provider CI attempts on commit `6021ec5` and in [follow-up run #49101705848](https://github.com/km-arc/Naravel/actions/runs/49101705848); the Cache/provider suites had no skipped cases. The tests inspect server TTL and verify near-expiry survival/eventual expiry. Local execution skipped them because `NARAVEL_TEST_MEMCACHED` was unset.

### MCD-011 — The meaning of an explicit zero lifetime is different between Memcached and the test fake

- **In everyday words:** Passing zero as a lifetime is not defined by the shared cache contract. Memcached treats it like “never expire,” while the test fake rejects it.
- **A realistic example:** A test using `CacheFake` fails for a zero lifetime, but a real Memcached deployment may store the item without an expiry.
- **What we checked:** `MemcachedCacheStore` forwards `ttl ?? TimeSpan.Zero`; Enyim 3.5.2 encodes zero as Memcached's no-expiry value. `CacheFake` rejects explicitly supplied non-positive TTLs. `ICacheStore` documentation does not define the zero case.
- **Why that proves the mismatch:** The same API call has different results in the fake and the real adapter.
- **What is proven, and what is not:** Since the change of PR #319, a zero or negative lifetime removes the key in Memory, Redis, Memcached and the fake, and the shared contract ran against real Redis and Memcached servers in CI without a failure. The CI log lists no test names, so this is read from the passing test project, not from the names. Not proven here: how the old Memory and Redis code behaved with zero, and callers outside this repository.
- **Safe outcome and proof:** The owner chose immediate expiry (option A) on 2026-11-21 instead of the recommended rejection of zero: a lifetime of zero or less removes the key everywhere, and only `null` never expires. The same zero, negative and null cases are checked across Memory, Redis, Memcached and the fake by the shared contract.
