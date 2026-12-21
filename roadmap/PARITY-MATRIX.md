# Laravel → Naravel parity matrix

This is a stage-scoped map, not a commitment to reproduce PHP APIs mechanically. Prefer .NET-native functionality where
it is sufficient; each stage's PDR makes the feature-by-feature adoption decision. Member-level inventories should be
checked against the referenced Laravel 13 API page when implementing, not duplicated here.

## R37 — Lease, fencing and reservation hardening

- Laravel surface: atomic lock leases, stale-worker terminal operations and queue reclaim.
- Naravel: `FencingGuarantee`, owner-checked lock scripts, fake-clock lease lifecycle, reservation tokens, reclaimable queue state and explicit Memcached/broker capabilities.
- Value: stale owners are no-ops and Redis fencing limitations are explicit; resource-side enforcement remains required.
- Native baseline: .NET `TimeProvider`, async cancellation and database/Lua/file atomic primitives; RabbitMQ/Kafka own redelivery.
- API reference: stage-specific audit AV-002/AV-020 through AV-024; no additional Laravel API is claimed.

## R38 — Release 0.4.0: release gates, release commit, published-version smoke

- Laravel surface: none; this is release engineering for the packages that already exist.
- Naravel: validate the 0.4.0 package and public API baselines, record owner-approved dispositions, remove the stale template availability note in the release PR, and have the owner complete the tag, publish and no-exclude package smoke.
- Value: the 0.4.0 release has an explicit API baseline and accurate release notes, and its published packages are verified together from a consumer project.
- Native baseline: none; the release uses the repository's existing check scripts and workflows.

## R39 — NuGet package pages v2

- Laravel surface: none; this is package-distribution and consumer-documentation refinement, not a Laravel feature.
- Naravel: package pages describe installation needs and providers, verified quickstarts, configuration, tests, documented limits and related packages.
- Value: users get concise, source-verified package guidance, and tests catch drift in copyable examples.
- Native baseline: NuGet's existing package README metadata and Markdown pages; no runtime API or dependency is added.

## R40 — Release 0.4.1

## R00 — Queue correctness and project verification

- Laravel surface: `Illuminate\Contracts\Queue\ShouldQueue`, `Illuminate\Bus\PendingChain`, chain continuation and job
  serialization contracts.
- Naravel: `Naravel.Queue` serializer, dispatcher, `ChainLink`, `QueueWorkerService`.
- Value: deterministic type failures and predictable connection selection through every chained dispatch.
- Native baseline: `System.Text.Json` and .NET runtime type checks; preserve Naravel's typed `IJob` contract.
- API reference: [Laravel API 13.x](https://api.laravel.com/docs/13.x/index.html).

## R01 — Driver integration testing and CI matrix

- Laravel surface: queue and cache connection/provider behavior as exercised by real backing services.
- Naravel: Queue Redis/Database/RabbitMQ/Kafka and Cache Redis/Memcached provider contracts, env-gated integration tests, Redis atomic scripts, Kafka ordered commits, and CI service matrix.
- Value: detect serialization, acknowledgement, expiry, topology, and OS-specific failures that fakes cannot reveal; document broker-specific ordering limits.
- Native baseline: use provider-supported clients and existing CI; container dependencies require owner approval.
- API reference: [Illuminate Queue](https://api.laravel.com/docs/13.x/Illuminate/Contracts/Queue/Queue.html).

## R02 — Filesystem API parity (completed)

- Laravel surface: `Illuminate\Filesystem\Filesystem`, `Illuminate\Contracts\Filesystem\Filesystem`, storage disk operations.
- Naravel: `Naravel.Filesystem` manager, local and S3 drivers, `IStorageDriver`.
- Value: named disks, Laravel-like storage ergonomics, and portable driver selection; local filesystem APIs remain .NET-native.
- Native baseline: `System.IO`, `IFileProvider`, and AWS SDK where appropriate.
- API reference: [Illuminate Filesystem](https://api.laravel.com/docs/13.x/Illuminate/Filesystem/Filesystem.html).

## R03 — Shared Redis connections

- Laravel surface: Redis manager / connection resolution and reusable named connections.
- Naravel: `Naravel.Redis` (implemented, R03): named shared connections used by Cache.Redis and Queue.Redis.
- Value: consistent named connection configuration, reuse, and lifecycle management without duplicate pools.
- Native baseline: provider client APIs remain underneath; do not create a wrapper that hides useful .NET client capabilities.
- API reference: [Illuminate Redis](https://api.laravel.com/docs/13.x/Illuminate/Redis/RedisManager.html).

## R04 — Cache, locks, rate limiting

- Laravel surface: `Illuminate\Contracts\Cache\Repository`, cache tags, atomic locks, `Illuminate\Cache\RateLimiter`.
- Naravel: Cache/tagging/scoping (PDR-007), Memory/Redis lock providers (PDR-026; Memcached is cache-only), and Cache-backed fixed-window RateLimiter (PDR-007a) with first-write-only TTL increments; a short boundary interval may admit up to 2x the configured limit. A limiter-specific Redis-atomic fast path is deferred.
- Value: simple cache-aside, named stores, scoped keys, invalidation, atomic coordination, and shared rate-limit state.
- Native baseline: `IMemoryCache`, distributed cache abstractions, and `System.Threading.RateLimiting`; retain only the cohesive
  behavior .NET does not provide with the required provider semantics.
- API reference: [Illuminate Cache](https://api.laravel.com/docs/13.x/Illuminate/Cache/RateLimiter.html).

## R05 — HTTP middleware and routing completion

- Laravel surface: `Illuminate\Routing\Router`, route registration, middleware, signed URLs, throttle and maintenance behavior.
- Naravel: Stage 4a routing plus Stage 4b throttle (local fixed window), signed URLs, maintenance, cache/input/guest middleware, and conventional MVC controller resource mapping.
- Value: concise route/middleware composition on top of ASP.NET Core.
- Native baseline: ASP.NET Core routing/middleware, Data Protection, and `System.Threading.RateLimiting`; throttle and maintenance state are process-local by default (R31 adds an optional shared store for throttle only).
- API reference: [Illuminate Routing](https://api.laravel.com/docs/13.x/Illuminate/Routing/Router.html).

## R06 — Events

- Laravel surface: `Illuminate\Contracts\Events\Dispatcher`, listener/subscriber registration and dispatch.
- Naravel: future Events module, with queued listener integration evaluated against Naravel.Queue.
- Value: decoupled application events and explicit listener lifecycle.
- Native baseline: .NET delegates, DI, and hosted services; do not reproduce PHP discovery/reflection mechanics by default.
- API reference: [Illuminate Events](https://api.laravel.com/docs/13.x/Illuminate/Events/Dispatcher.html).

## R07 — Queue completion A

- Laravel surface: `Illuminate\Contracts\Queue\Job`, failed job provider, queue middleware, batches and worker controls.
- Naravel: failed-job storage and retry, reclaim attempts and per-job timeouts, persistent Database/Redis batches,
  worker controls, RabbitMQ.Client 7 async operations, queue metrics/tracing and a dispatcher fake.
- Value: reliable failure recovery, batch coordination and consistent provider behavior.
- Native baseline: hosted services, cancellation, health checks and provider-native acknowledgement.
- API reference: [Illuminate Queue Worker](https://api.laravel.com/docs/13.x/Illuminate/Queue/Worker.html).

## R08 — Queue completion B

- Laravel surface: unique jobs, overlap prevention, rate-limited jobs and exception throttling.
- Naravel: `Naravel.Queue.Coordination` (opt-in, needs Cache) plus a small core: per-job middleware (`IHasJobMiddleware`), explicit
  `JobContext.Release/Skip` outcomes, and `IUniqueJob` with `IUniqueJobGate`.
- Value: prevent duplicate or conflicting work using explicit .NET contracts.
- Native baseline: distributed coordination must use an approved Cache/Redis abstraction; do not promise cross-process uniqueness from memory-only locks.
- API reference: [Illuminate Queue Middleware](https://api.laravel.com/docs/13.x/Illuminate/Queue/Middleware/WithoutOverlapping.html).

| Laravel | Naravel | Difference |
|---|---|---|
| `ShouldBeUnique` | `IUniqueJob` | Rejected dispatch returns `null` (`Task<string?>`); default lock lifetime is 1 hour, not unbounded; not allowed in chains or batches. |
| `ShouldBeUniqueUntilProcessing` | `IUniqueJob.UniqueUntilProcessing => true` | Same meaning. |
| `WithoutOverlapping` | `WithoutOverlapping(key)` | Key is caller-supplied text; default lock lifetime 15 minutes (middleware cannot see the job timeout). |
| `RateLimited` | `RateLimited(limiter, max, window, subject)` | Uses the R04 fixed-window limiter, which can pass up to 2x at a window boundary. |
| `ThrottlesExceptions` | `ThrottlesExceptions(max, window, backoff, key)` | Circuit-breaker semantics; counters live in the Cache store. |
| `$job->release()` / `delete()` in middleware | `JobContext.Release(delay)` / `Skip()` | Explicit outcomes instead of exceptions; a middleware that does neither nor calls `next` fails the job (pre-1.0 breaking). |
| Debounce (`Debounced`) | not ported | Moved to `roadmap/BACKLOG.md` by the owner (2026-10-13). |
| Memory-only guarantees | single process | `AddQueueCoordination()` warns at startup when a Memory cache is combined with a non-Memory queue driver. |

## R09 — Mail

- Laravel surface: `Illuminate\Contracts\Mail\Mailer`, mailables and transport configuration.
- Naravel: `Naravel.Mail` core (Mailable, `MailManager` on Foundation, `log`/`array` transports, `MailFake`, `IMailQueue` seam) per PDR-013/PDR-013a; `Naravel.Mail.Queue` (queued sending, message-data payload) and `Naravel.Mail.Smtp` (MailKit, TLS by default) are implemented.
- Value: typed messages, testable transport selection, optional queued delivery.
- Native baseline: `System.Net.Mail` is limited; evaluate modern provider libraries only through the PDR/dependency gate.
- API reference: [Illuminate Mail](https://api.laravel.com/docs/13.x/Illuminate/Contracts/Mail/Mailer.html).

## R10 — Notifications

- Laravel surface: `Illuminate\Contracts\Notifications\Dispatcher`, notification channels and notifiable routing.
- Naravel: `Naravel.Notifications` core (`INotificationSender`, typed `INotificationChannel<T>` chosen by name, log channel, `NotificationFake`) with opt-in `Naravel.Notifications.Mail` and `Naravel.Notifications.Queue` per PDR-014; Events is not a dependency.
- Value: multi-channel delivery from one typed notification.
- Native baseline: DI and channel/provider abstractions; avoid magic model traits.
- API reference: [Illuminate Notifications](https://api.laravel.com/docs/13.x/Illuminate/Notifications/ChannelManager.html).

## R11 — Session

- Laravel surface: `Illuminate\Contracts\Session\Session`, session store and HTTP middleware.
- Naravel: none. PDR-015 `DECLINED`; recipe in `docs/en/session.md`.
- Value: framework-neutral session access and consistent middleware integration where ASP.NET defaults are insufficient.
- Native baseline: ASP.NET Core `ISession` and session middleware first.
- API reference: [Illuminate Session](https://api.laravel.com/docs/13.x/Illuminate/Session/Store.html).

## R12 — Auth-lite and deferred middleware

- Laravel surface: guards, user resolution, `auth`, `can`, `verified`, password confirmation.
- Naravel: none. PDR-016 `DECLINED`; recipe in `docs/en/auth.md`; the built-in `guest` alias stays.
- Value: concise composition over ASP.NET Core Identity/authentication/authorization, not a replacement identity system.
- Native baseline: ASP.NET Core Authentication, Authorization and Identity.
- API reference: [Illuminate Auth](https://api.laravel.com/docs/13.x/Illuminate/Auth/AuthManager.html).

## R13 — Console and Scheduling

- Laravel surface: Artisan commands and `Illuminate\Console\Scheduling\Schedule`.
- Naravel: `Naravel.Scheduling` (named schedule, hosted service, `WithoutOverlapping` and `OnOneServer` over `ICacheLock`, `SchedulerFake`) per PDR-017; Commands are `DECLINED` in favour of a documented `System.CommandLine` recipe. `route:list` and maintenance commands remain separate questions.
- Value: typed command registration and hosted scheduling only if .NET hosting does not already meet the need.
- Native baseline: `System.CommandLine`, Generic Host, hosted services, and deployment schedulers.
- API reference: [Illuminate Console Scheduling](https://api.laravel.com/docs/13.x/Illuminate/Console/Scheduling/Schedule.html).

## R14 — Broadcasting

- Laravel surface: `Illuminate\Contracts\Broadcasting\Factory` and broadcaster channels.
- Naravel: `Naravel.Broadcasting` (PDR-018): `IBroadcastable`, channel rules, presence member lists in the shared cache, `signalr`/`log`/`null` drivers, `BroadcastFake`; see `docs/en/broadcasting.md`.
- Value: typed real-time event delivery behind provider-specific transports.
- Native baseline: ASP.NET Core SignalR.
- API reference: [Illuminate Broadcasting](https://api.laravel.com/docs/13.x/Illuminate/Contracts/Broadcasting/Factory.html).

## R15 — Hashing

- Laravel surface: `Illuminate\Contracts\Hashing\Hasher`, password hash/verify.
- Naravel: future small typed service around approved .NET password hashing functionality.
- Value: consistent secure password verification/configuration without duplicating cryptography.
- Native baseline: `Microsoft.AspNetCore.Identity.IPasswordHasher<TUser>` and .NET cryptographic APIs.
- API reference: [Illuminate Hashing](https://api.laravel.com/docs/13.x/Illuminate/Contracts/Hashing/Hasher.html).

## R16 — Pagination

- Laravel surface: `Illuminate\Contracts\Pagination\Paginator`, `LengthAwarePaginator` and cursor pagination.
- Naravel: `Naravel.Pagination` (length-aware, simple and cursor results with Laravel's JSON) and `Naravel.Pagination.EntityFrameworkCore` (`PaginateAsync`, `SimplePaginateAsync`, `CursorPaginateAsync`); see PDR-020 and `docs/en/pagination.md`.
- Value: stable API response metadata and safe cursor-based large result traversal.
- Native baseline: LINQ, EF Core query operators, and ASP.NET Core response conventions.
- API reference: [Illuminate Pagination](https://api.laravel.com/docs/13.x/Illuminate/Contracts/Pagination/Paginator.html).

## R17 — Release hardening

- Laravel surface: no single class; validate parity claims across the implemented public surface.
- Naravel: package/API review, dependency audit, docs, samples, CI and compatibility evidence.
- Value: reliable release and honest claims rather than broad unchecked parity.
- Native baseline: NuGet, .NET analyzers, CI matrix and dependency audit tooling.
- API reference: review the Laravel API pages named by completed stages only.

## R18 — Encryption

- Laravel surface: `Illuminate\Encryption\Encrypter`, `Crypt`, `ShouldBeEncrypted` queue jobs.
- Naravel: `Naravel.Encryption` (thin facade over ASP.NET Core Data Protection) plus the optional `Naravel.Queue.Encryption` adapter (implemented, R18).
- Value: one-line encrypt/decrypt and encrypted job payloads without custom cryptography.
- Native baseline: `IDataProtector` / `IDataProtectionProvider`; never implement cryptographic primitives.
- API reference: [Illuminate Encryption](https://api.laravel.com/docs/13.x/Illuminate/Encryption/Encrypter.html).

## R19 — Query builder: Database core, SQLite and basic queries

- Laravel surface: the Laravel query builder; method ownership is listed in [QUERY-BUILDER-COVERAGE.md](QUERY-BUILDER-COVERAGE.md).
- Naravel: `Naravel.Database` (PDR-022), own SQL compiler with MySQL, PostgreSQL, SQL Server and SQLite grammars, Dapper execution, EF Core interop.
- Value: one dynamic, injection-safe query surface across four databases without owning entities or migrations.
- Native baseline: ADO.NET, EF Core LINQ/`FromSql` and Dapper; the builder only fills the dynamic-composition gap.
- API reference: [Laravel Query Builder](https://laravel.com/docs/queries).

## R20 — Query builder: MySQL, PostgreSQL and SQL Server

- Laravel surface: the Laravel query builder; method ownership is listed in [QUERY-BUILDER-COVERAGE.md](QUERY-BUILDER-COVERAGE.md).
- Naravel: `Naravel.Database` (PDR-022), own SQL compiler with MySQL, PostgreSQL, SQL Server and SQLite grammars, Dapper execution, EF Core interop.
- Value: one dynamic, injection-safe query surface across four databases without owning entities or migrations.
- Native baseline: ADO.NET, EF Core LINQ/`FromSql` and Dapper; the builder only fills the dynamic-composition gap.
- API reference: [Laravel Query Builder](https://laravel.com/docs/queries).

## R21 — Query builder: Where family, joins, grouping and ordering helpers

- Laravel surface: the Laravel query builder; method ownership is listed in [QUERY-BUILDER-COVERAGE.md](QUERY-BUILDER-COVERAGE.md).
- Naravel: `Naravel.Database` (PDR-022), own SQL compiler with MySQL, PostgreSQL, SQL Server and SQLite grammars, Dapper execution, EF Core interop.
- Value: one dynamic, injection-safe query surface across four databases without owning entities or migrations.
- Native baseline: ADO.NET, EF Core LINQ/`FromSql` and Dapper; the builder only fills the dynamic-composition gap.
- API reference: [Laravel Query Builder](https://laravel.com/docs/queries).

## R22 — Query builder: Aggregates, existence and streaming

- Laravel surface: the Laravel query builder; method ownership is listed in [QUERY-BUILDER-COVERAGE.md](QUERY-BUILDER-COVERAGE.md).
- Naravel: `Naravel.Database` (PDR-022), own SQL compiler with MySQL, PostgreSQL, SQL Server and SQLite grammars, Dapper execution, EF Core interop.
- Value: one dynamic, injection-safe query surface across four databases without owning entities or migrations.
- Native baseline: ADO.NET, EF Core LINQ/`FromSql` and Dapper; the builder only fills the dynamic-composition gap.
- API reference: [Laravel Query Builder](https://laravel.com/docs/queries).

## R23 — Query builder: Insert, update, upsert and delete

- Laravel surface: the Laravel query builder; method ownership is listed in [QUERY-BUILDER-COVERAGE.md](QUERY-BUILDER-COVERAGE.md).
- Naravel: `Naravel.Database` (PDR-022), own SQL compiler with MySQL, PostgreSQL, SQL Server and SQLite grammars, Dapper execution, EF Core interop.
- Value: one dynamic, injection-safe query surface across four databases without owning entities or migrations.
- Native baseline: ADO.NET, EF Core LINQ/`FromSql` and Dapper; the builder only fills the dynamic-composition gap.
- API reference: [Laravel Query Builder](https://laravel.com/docs/queries).

## R24 — Query builder: Unions, subqueries, CTEs, locks, raw and debugging

- Laravel surface: the Laravel query builder; method ownership is listed in [QUERY-BUILDER-COVERAGE.md](QUERY-BUILDER-COVERAGE.md).
- Naravel: `Naravel.Database` (PDR-022), own SQL compiler with MySQL, PostgreSQL, SQL Server and SQLite grammars, Dapper execution, EF Core interop.
- Value: one dynamic, injection-safe query surface across four databases without owning entities or migrations.
- Native baseline: ADO.NET, EF Core LINQ/`FromSql` and Dapper; the builder only fills the dynamic-composition gap.
- API reference: [Laravel Query Builder](https://laravel.com/docs/queries).

## R25 — Query builder: Transactions and EF Core interop

- Laravel surface: the Laravel query builder; method ownership is listed in [QUERY-BUILDER-COVERAGE.md](QUERY-BUILDER-COVERAGE.md).
- Naravel: `Naravel.Database` (PDR-022), own SQL compiler with MySQL, PostgreSQL, SQL Server and SQLite grammars, Dapper execution, EF Core interop.
- Value: one dynamic, injection-safe query surface across four databases without owning entities or migrations.
- Native baseline: ADO.NET, EF Core LINQ/`FromSql` and Dapper; the builder only fills the dynamic-composition gap.
- API reference: [Laravel Query Builder](https://laravel.com/docs/queries).

## R26 — Query builder: Pagination integration

- Laravel surface: the Laravel query builder; method ownership is listed in [QUERY-BUILDER-COVERAGE.md](QUERY-BUILDER-COVERAGE.md).
- Naravel: `Naravel.Database` (PDR-022), own SQL compiler with MySQL, PostgreSQL, SQL Server and SQLite grammars, Dapper execution, EF Core interop.
- Value: one dynamic, injection-safe query surface across four databases without owning entities or migrations.
- Native baseline: ADO.NET, EF Core LINQ/`FromSql` and Dapper; the builder only fills the dynamic-composition gap.
- API reference: [Laravel Query Builder](https://laravel.com/docs/queries).

## Coverage — all Laravel 13 `Illuminate\*` namespaces (REVIEW-01)

Disposition only; each real adoption still needs its PDR. `Native` = .NET already solves it, nothing to build.

| Namespace | Disposition | Where |
|---|---|---|
| Auth | Native (`RequireAuthorization`; recipe, no package; PDR-016 `DECLINED`, `guest` alias kept) | R12 |
| Broadcasting | Adapted (`Naravel.Broadcasting` over SignalR; PDR-018) | R14 |
| Bus (chains, batches) | Part of Queue | R00, R07 |
| Cache | Done, including the RateLimiter | R04 |
| Concurrency | Native (`Task.WhenAll`, `Parallel`) | - |
| Config | Native (`IConfiguration`, `IOptionsMonitor`) | PDR-004 |
| Console | Native (`System.CommandLine`; recipe, no package) and Scheduling adapted (`Naravel.Scheduling`) | R13 |
| Container | Native (`Microsoft.Extensions.DependencyInjection`) | PDR-002 |
| Contracts | Per-module interfaces | - |
| Cookie | Native (ASP.NET Core) | - |
| Database: query builder | Adapted (own compiler, Dapper, EF interop; PDR-022) | R19-R26 |
| Database: Eloquent, migrations | Native (EF Core); out of scope | BACKLOG |
| Encryption | Thin facade over Data Protection (OD-03) | R18 |
| Events | Adapt | R06 |
| Filesystem | Done | R02 |
| Foundation | Manager done; Application/Kernel = Native | PDR-002 |
| Hashing | Native (`IPasswordHasher`); PDR-019 approved with no package | R15 |
| Http (request/response) | Native ASP.NET Core; **HTTP client**: Native `HttpClientFactory` | - |
| Image | Unassessed | BACKLOG |
| JsonSchema | Native (`System.Text.Json.Schema`) | - |
| Log | Native (`ILogger`) | - |
| Mail | Adapted (MailKit wrapped, optional) | R09 |
| Notifications | Adapted (typed channels, opt-in Mail and Queue adapters) | R10 |
| Pagination | Adapt (cursor value) | R16 |
| Pipeline | Native (delegates/middleware); revisit if Routing needs shared engine | - |
| Process | Native (`System.Diagnostics.Process`) | - |
| Queue | Done (core and completion) | R00, R07, R08 |
| Redis | Adapt shared connections | R03 |
| Routing | Done (middleware and routing completion) | R05 |
| Session | Native (`ISession` over `IDistributedCache`; recipe, no package; PDR-015 `DECLINED`) | R11 |
| Support (Str, Collection, helpers) | Native; no port | BACKLOG |
| Testing (`*::fake`) | Fake per module (DoD S3) | every stage; Queue in R07 |
| Translation | Native (`IStringLocalizer`) | - |
| Validation / Form Requests | Not built (OD-04): document FluentValidation/DataAnnotations | BACKLOG |
| View | Native (Razor/Minimal API) | - |

## R27 — Foundation NuGet package README

- Laravel surface: none; this is a package-distribution and consumer-documentation correction, not a Laravel feature.
- Naravel: `Naravel.Foundation` embeds its English module guide as the package-root `README.md` and declares that path through NuGet's `readme` metadata.
- Value: NuGet Gallery and supported package clients can display the actual Foundation guide rather than reporting a missing README or showing the monorepo overview.
- Native baseline: use the SDK's `PackageReadmeFile` MSBuild property and a packed Markdown file; no custom packaging dependency is needed.

## R28 — NuGet README for every package

- Laravel surface: none; this is a package-distribution and consumer-documentation correction, not a Laravel feature.
- Naravel: every package embeds a short English package page as its root `README.md` and declares it through NuGet's `readme` metadata; the page links the authoritative English module guide.
- Value: nuget.org shows what each package is, how to install it, what it depends on and where its guide is, instead of reporting a missing README (or, for Routing, the repository overview).
- Native baseline: the SDK's `PackageReadmeFile` MSBuild property and a packed Markdown file, as in R27; no custom packaging dependency.

## R29 — Public API baseline at 0.1.0

- Laravel surface: none; this is release bookkeeping for the .NET public API, not a Laravel feature.
- Naravel: the public API published as 0.1.0 is recorded in each project's `PublicAPI.Shipped.txt`, so the PublicApiAnalyzers rules report a removed or changed public member in later versions.
- Value: a breaking change after 0.1.0 fails the build instead of reaching consumers, and new API stays visible in `Unshipped` until its release.
- Native baseline: the Roslyn PublicApiAnalyzers convention (`Shipped` / `Unshipped`), already enabled in `Directory.Build.props`; no new dependency.

## R30 — Consumer install smoke test for the packed packages

- Laravel surface: none; this is release verification for the .NET packages, not a Laravel feature.
- Naravel: a script installs every packed package into a consumer outside the repository, loads every assembly and runs the existing smoke program against the packages, in CI before anything is pushed and on demand against a published version.
- Value: a missing dependency, a framework reference that does not flow or a version range that does not resolve is found before an immutable version reaches nuget.org, instead of by the first user.
- Native baseline: `dotnet restore`/`build` with NuGet package source mapping; no new dependency.

## R31 — Shared store for the route `throttle` middleware (PDR-024)

- Laravel surface: `throttle` middleware backed by the cache store, so one quota is shared by every server that uses the same cache (Laravel's `RateLimiter` over Redis).
- Naravel: Routing gets a small `IThrottleStore` seam with today's in-process limiter as the default; a new package adds `AddNaravelSharedThrottle(storeName)`, a clock-aligned fixed-window counter over `ICacheStore.IncrementAsync` (one store call per request, no lock). A store failure degrades to the per-instance limiter by default, with a per-policy `FailClosed` opt-in (and an explicit `FailOpen`, which still does not admit a client that has already gone), a store timeout and one circuit breaker per store.
- Value: N instances behind a load balancer enforce one limit instead of N, and a restarted instance keeps the quota, without making every Routing user depend on Cache or a Redis round trip. Laravel's behavior on a store outage (an exception, so a 500) is deliberately not copied.
- Native baseline: `System.Threading.RateLimiting` stays the default and the degraded limiter; it cannot share state between processes, and no native .NET component does.

## R32 — Hardening: the throttle partition key and the records of D-82 to D-87

- Laravel surface: none; this is hardening of code that already exists, not a Laravel feature.
- Naravel: the route `throttle` middleware builds its partition key so that two different policy, endpoint and subject triples cannot share a key, and the audit findings of the Foundation `Manager` and of the throttle breaker are recorded as resolved.
- Value: names that contain the separator cannot mix the counters of two partitions in a shared store, and this is fixed before the key becomes part of a released `IThrottleStore`.
- Native baseline: plain string building; no new dependency.

## R33 — Release 0.2.0: the release gates, the release commit and the published-version smoke

- Laravel surface: none; this is release engineering for the packages that already exist.
- Naravel: the consumer smoke blocks a change that stops the packed packages from installing, a version tag cannot publish while any `PublicAPI.Unshipped.txt` still has an entry, and 0.2.0 is released and then installed from nuget.org without leaving a package out.
- Value: the fixes of the Foundation `Manager` and the throttle partition key, and the shared throttle store of `Naravel.Routing.Cache`, reach users from nuget.org, and a release cannot go out with an unshipped API or with a package that does not install.
- Native baseline: none; the checks are Python scripts and workflow steps like the existing ones.

## R34 — Project starter: the `Naravel.Templates` template pack

- Laravel surface: `laravel new` and `composer create-project laravel/laravel` (a project with `app/`, `config/`, `routes/`, `resources/`, `storage/` and `tests/`), `config/*.php` with the drivers of each module, `.env`, and the `make:job`, `make:event`, `make:listener`, `make:mail` and `make:controller` generators. `key:generate` and `.env` are not ported (PDR-025 D6); the Artisan command layer stays declined (PDR-017).
- Naravel: a `dotnet new` template pack, installed once with `dotnet new install Naravel.Templates`, that creates a working application with `dotnet new naravel -n Blog` (defaults that need no external service; parameters for the database, cache, queue and mail drivers) and item templates (`naravel-job` and four more) that stand in for the `make:*` generators.
- Value: a new user gets a runnable project, a structure and a sample configuration in one command, pinned to the package version that the template was released with, and CI generates, builds, tests and starts it from the packed packages on every change.
- Native baseline: `dotnet new web` and `dotnet add package` plus the hand-written registration of the guides; the template engine of the .NET SDK does the generation, so no tool and no runtime code is added.

## R35 — Distributed lock and lease hardening

- Laravel surface: cache-backed locks and scheduler overlap prevention, with explicit lease renewal and ownership semantics.
- Naravel: Memory and Redis remain supported lock providers; Memcached remains a cache-store provider only. Lease renewal is cooperative and bounded by `MaxHold`; the lost token notifies/cancels cooperative work but is not fencing.
- Value: remove a provider whose release race can delete another holder's lock, prevent silent weakening to a process-local/fixed lease, and make scheduler overlap behavior testable.
- Native baseline: `SemaphoreSlim` is process-local and cannot coordinate independent hosts; no built-in .NET primitive supplies the required distributed lease. Fencing is deferred until the protected resource can atomically reject stale tokens.

## R36.1 — Architecture hardening: foundations

- Laravel surface: cache expiry and queue timing; this package establishes shared time and non-blocking Redis initialization.
- Naravel: Cache/Queue `TimeProvider`, Redis lazy async connection initialization and secret-retention handling, plus native async Memcached counter operations through the evaluated Aerx client.
- Value: deterministic time behavior and no synchronous Redis connection work on async request paths.
- Native baseline: `TimeProvider`, `Manager.DriverAsync` for cheap handle resolution, an async-lazy `IRedisConnection.GetMultiplexerAsync`, `IOptionsMonitor`, and StackExchange.Redis `ConnectAsync`.
- Decision: [PDR-027](../docs/pdr/en/PDR-027-architecture-hardening.md).

## R36.2 — Architecture hardening: cache semantics

- Laravel surface: cache tags, counters and cache-backed telemetry.
- Naravel: bounded random tag generations, shared counter semantics, independent Memcached topologies and bounded Cache/Lock instruments.
- Value: safe invalidation lifecycle, consistent provider behavior and bounded telemetry cardinality.
- Native baseline: provider atomic operations and `System.Diagnostics.Metrics`/`ActivitySource`.
- Decision: [PDR-027](../docs/pdr/en/PDR-027-architecture-hardening.md).
- Status: DONE — bounded tag generations, native counter semantics, isolated Memcached topology clients and bounded telemetry are implemented and covered by PR CI.

## R36.3 — Architecture hardening: locks

- Laravel surface: atomic cache locks and scheduler/unique-job coordination.
- Naravel: redesigned owner/fencing lock contract across Redis and Memory, with explicit Memcached limitation.
- Value: bind ownership and fencing metadata atomically and allow participating resources to reject stale work.
- Native baseline: Redis Lua and in-process atomic synchronization; cancellation remains cooperative without resource-side validation.
- Decision: [PDR-027](../docs/pdr/en/PDR-027-architecture-hardening.md).
- Status: DONE — owner/fencing leases, Redis Lua, Memory counters, Memcached explicit unsupported behavior, and reservation-confirmed unique-job lock release are implemented and covered by PR CI.

## R36.4 — Architecture hardening: queue reliability

- Laravel surface: batch dispatch, queue connection selection, file-backed records and queue-size reporting.
- Naravel: partial-batch reconciliation, configured Database store identity, atomic File writes/quarantine and consistent ready/delayed size contracts.
- Value: avoid permanently partial batches, misrouted follow-up work, corrupt-record blockage and misleading pending counts.
- Native baseline: persisted state, same-volume atomic moves and provider snapshots; no claim of cross-provider atomic publication or broker-wide atomic size.
- Decision: [PDR-027](../docs/pdr/en/PDR-027-architecture-hardening.md).
- Status: DONE — AD-009 durable batch recovery, AD-015 configured Database enqueue binding, FILE-005 atomic/quarantine File writes and RQM-002 ready/delayed size reporting are implemented and covered by PR CI.