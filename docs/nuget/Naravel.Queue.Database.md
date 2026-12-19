# Naravel.Queue.Database

[![NuGet](https://img.shields.io/nuget/v/Naravel.Queue.Database.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Queue.Database)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Queue.Database.svg)](https://www.nuget.org/packages/Naravel.Queue.Database)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

EF Core-backed queue driver for Naravel.Queue - works with any EF Core provider (SQL Server, PostgreSQL, SQLite, MySQL).

| Package | Needs | Providers |
|---|---|---|
| `dotnet add package Naravel.Queue.Database` | `Naravel.Queue`, EF Core Relational, and your selected EF Core provider | Any EF Core provider; the sample uses SQLite |

## What you get

- **Your own database is the queue.** `ConfigureQueueJobs()` maps the jobs, failed-jobs, batch and batch-member tables onto your `DbContext`.
- **No locking hints.** A worker claims a job with a compare-and-swap update, so two workers cannot take the same row on any provider.
- **Priorities and delays.** Jobs come out by priority, then by the time they become available.
- **Fenced reservations.** A worker that outlives its visibility timeout cannot acknowledge the copy that another worker now owns; the job simply runs a second time.
- **Unique-job token persistence.** The `QueueJobs` table includes nullable `ReservationId` and `UniqueOwnerToken` columns. Apply both through an EF migration before deploying the 0.4.0 schema; see the [migration guide](https://github.com/km-arc/Naravel/blob/main/docs/migration/0.3-to-0.4.md#unique-job-locks-and-queue-reservations).
- **Dispatch inside your transaction.** `AddNaravelDatabaseEnqueuer()` binds to the sole default Database store; specify a store name when multiple Database stores are configured.
- **Batch history you can prune.** `DatabaseBatchRepository<TContext>` implements `IPrunableBatchRepository`: `PruneFinishedAsync` deletes, with one `DELETE`, the batches that are finished and whose callbacks were all delivered, and never a running batch or one with undelivered callbacks.

## Quick start

Illustrative: provide your own `DbContext`, EF Core provider, and migration. The SQLite schema and driver contracts are exercised in the provider test project.

```json
{
  "NaravelQueue": {
    "Default": "db",
    "Stores": { "db": { "Driver": "database" } }
  }
}
```

```csharp
using Microsoft.EntityFrameworkCore;
using Naravel.Queue.Dispatch;
using Naravel.Queue.Database;
using Naravel.Queue.Extensions;
using Naravel.Queue.Jobs;

var builder = WebApplication.CreateBuilder(args);
// AppDbContext is your own context. UseSqlite comes from the Microsoft.EntityFrameworkCore.Sqlite package, which
// Naravel.Queue.Database does not install: use the provider package of your own database instead
builder.Services.AddDbContextFactory<AppDbContext>(o => o.UseSqlite("Data Source=queue.db"));
builder.Services.AddQueue(builder.Configuration);
builder.Services.AddDatabaseDriver<AppDbContext>(builder.Configuration);
builder.Services.AddJob<SendWelcomeEmail>("mail.welcome");
builder.Services.AddQueueWorker();
var app = builder.Build();

app.MapPost("/welcome", async (IJobDispatcher dispatcher) =>
{
    await dispatcher.DispatchAsync(new SendWelcomeEmail());
    return Results.Accepted();
});

app.Run();

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<JobRecord> QueueJobs => Set<JobRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ConfigureQueueJobs();
}

public sealed class SendWelcomeEmail : Job
{
    public override Task HandleAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}
```

Expected result: after applying an EF Core migration that includes `ConfigureQueueJobs()`, `POST /welcome` stores a job in the context's queue table. Registration does not create schema.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `NaravelQueue:Default` | Empty; configure a store name | A configured queue store |
| `NaravelQueue:Stores:<name>:Driver` | None | `database` |
| `NaravelQueue:Stores:<name>:VisibilityTimeoutSeconds` | `300` | Positive number of seconds |

The database connection is configured on your `DbContext`; it is not a queue-store key. `AddDatabaseDriver<TContext>` reads these settings in [ServiceCollectionExtensions.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Queue.Database/ServiceCollectionExtensions.cs).

## Testing

The provider tests use SQLite and the shipped schema helper; `DatabaseSchemaTests` verifies the mapped tables and that the driver does not create them implicitly. This avoids a database service for the queue-driver contract tests.

## Limits and errors

`VisibilityTimeoutSeconds` must be positive. Direct construction with a non-positive timeout throws `ArgumentOutOfRangeException`: `The visibility timeout must be greater than zero.` An invalid configured value throws when the store is first resolved. Every `database` store using the same `TContext` shares the same queue table; use a different context type for a separate table. A migration is required before dispatch.

The driver stamps each reservation with a token; ack, release and failure operations only act on the current reservation. A worker that outlives its visibility timeout may run the job again.

## Related packages

| Package | Adds |
|---|---|
| [`Naravel.Queue`](https://www.nuget.org/packages/Naravel.Queue) | Jobs, retries with backoff, chaining, batching and the background worker |

## Learn more

- Queue: [English guide](https://github.com/km-arc/Naravel/blob/main/docs/en/queue.md)
- [Changelog](https://github.com/km-arc/Naravel/blob/main/CHANGELOG.md) · [Source and issues](https://github.com/km-arc/Naravel) · MIT license

Part of [Naravel](https://github.com/km-arc/Naravel): Laravel's names, .NET's type system. All Naravel packages share one version.
