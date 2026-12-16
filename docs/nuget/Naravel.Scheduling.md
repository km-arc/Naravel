# Naravel.Scheduling

[![NuGet](https://img.shields.io/nuget/v/Naravel.Scheduling)](https://www.nuget.org/packages/Naravel.Scheduling)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)

Run named, recurring tasks in a hosted service with optional overlap and one-server cache-lock guards.

## Install

| Package | Needs | Providers |
|---|---|---|
| `Naravel.Scheduling` | .NET 10; `Naravel.Cache` | A shared lock provider such as `Naravel.Cache.Redis` for multi-instance coordination |

## Quick start

There is no JSON configuration section; define schedules in code:

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddNaravelScheduling(schedule =>
{
    schedule.Call("heartbeat", (sp, ct) =>
    {
        var now = sp.GetRequiredService<TimeProvider>().GetUtcNow();
        Console.WriteLine($"{now:HH:mm} tick");
        return Task.CompletedTask;
    }).EveryMinute();
});
await builder.Build().RunAsync();
```

The hosted service runs the task once a minute, using UTC unless a task selects a time zone. `The_quickstart_task_gets_a_scope_and_the_time_provider_and_the_host_runs_it` verifies the registration and execution.
The `RunAsync` host loop is illustrative; the test invokes the scheduler with the configured task and verifies that the hosted service is registered.

## Execution model

- Each task run gets a new dependency-injection scope and the host's cancellation token.
- A task with no frequency runs every minute. `Cron` accepts five fields; seconds are not supported.
- `InTimeZone` changes the zone used to evaluate a schedule; without it, schedule times are UTC.
- `Weekdays()` is Monday through Friday. `Between(start, end)` includes both endpoints and can cross midnight.
- `When` and `Skip` predicates are evaluated at the start of the minute; a throwing predicate skips that task for that minute.
- The scheduler skips missed minutes rather than replaying them, and a late wake-up does not run the same minute twice.
- `WithoutOverlapping` skips a run while another holder owns its lock; `OnOneServer` keeps the per-minute lock until it expires.
- The overlap duration is a requested lease lifetime, not a maximum task runtime. The lease is renewed while the task runs.

## Tasks

### How do I run a task on weekdays?

```csharp
schedule.Call("daily-digest", (sp, ct) => digest.SendAsync(ct))
    .DailyAt(8, 0).Weekdays();
```

`Digest_runs_on_weekdays_only` verifies Monday runs and Saturday does not.

### How do I ensure one instance runs a scheduled minute?

```csharp
schedule.Call("daily-digest", (_, _) => Task.CompletedTask)
    .DailyAt(8, 0).OnOneServer();
```

Configure a shared cache lock before using this across instances. `Two_fakes_over_one_lock_run_a_one_server_task_once` verifies that a shared lock admits one scheduler.

### How do I test a schedule without waiting?

```csharp
using Naravel.Scheduling.Testing;
var fake = new SchedulerFake(schedule =>
    schedule.Call("daily-digest", (_, _) => Task.CompletedTask).DailyAt(8, 0));
var mondayAtEight = new DateTimeOffset(2026, 10, 26, 8, 0, 0, TimeSpan.Zero);
if (!fake.IsDue("daily-digest", mondayAtEight))
    throw new InvalidOperationException("The schedule was not due.");
await fake.RunAtAsync(mondayAtEight);
fake.AssertRan("daily-digest");
```

The weekday test uses this fake and a fixed time.

Common frequencies include `EveryMinute()`, `EveryFiveMinutes()`, `HourlyAt(minute)`, `DailyAt(hour, minute)`, `WeeklyOn(day, hour, minute)`, and `Cron(expression)`.
The cron expression has five fields and is evaluated in UTC unless `InTimeZone` is applied.

## Configuration

Scheduling is configured through `AddNaravelScheduling`, not JSON:

| Key | Default | Valid values |
|---|---|---|
| `SchedulingOptions.OverlapTtl` | 1 hour | Positive duration |
| `SchedulingOptions.SlotLockTtl` | 5 minutes | Positive duration |
| `Schedule.Every(interval)` | No frequency; task runs every minute | Whole number of minutes, at least one |

## Testing

`Naravel.Scheduling.Testing.SchedulerFake` evaluates and runs tasks at supplied times without starting a host or waiting for a timer. It uses the same schedule configuration and lock interface.

## Limits and errors

- `WithoutOverlapping` and `OnOneServer` use Cache leases. They are cooperative, non-fencing coordination: if a handler ignores cancellation after losing its lease, the scheduler cannot stop its work or fence writes to another resource.
- `OnOneServer` needs a lock shared across instances; Memory locks are process-local. A bad task name throws `ArgumentException`: `A task name may contain only ASCII letters, digits and . _ : - (it is used in lock keys and metric tags).`
- With a non-shared Memory lock, host startup throws `InvalidOperationException`. Exact message:

  > OnOneServer is used by daily-digest, but the cache lock driver 'MemoryLock' is not shared between processes, so every instance would run the task. Configure a shared lock driver (Redis or another provider whose `ICacheLock.IsShared` is `true`).
- Memcached does not provide Cache lock operations; use Memory for one process or a supported shared provider.

The exact startup error is asserted in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Scheduling.Tests/DocsExampleTests.cs). Lease loss and shared-lock behavior are described in the [Scheduling guide](https://github.com/km-arc/Naravel/blob/main/docs/en/scheduling.md).

## Related packages

- [Naravel.Cache](https://github.com/km-arc/Naravel/blob/main/docs/nuget/Naravel.Cache.md)
- [Scheduling guide](https://github.com/km-arc/Naravel/blob/main/docs/en/scheduling.md)
