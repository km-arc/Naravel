# Naravel.Queue

[![NuGet](https://img.shields.io/nuget/v/Naravel.Queue)](https://www.nuget.org/packages/Naravel.Queue)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)

Dispatch typed background jobs through named drivers, with retries, workers, chaining, and batches.

## Install

| Package | Needs | Providers |
|---|---|---|
| `Naravel.Queue` | .NET 10; `Naravel.Foundation` and hosting abstractions | Install one driver: `Naravel.Queue.Memory`, `.File`, `.Redis`, `.Database`, `.RabbitMQ`, or `.Kafka` |
| `Naravel.Queue.Coordination` | `Naravel.Queue` and `Naravel.Cache` | Cache lock/counter provider for shared coordination |

## Quick start

`appsettings.json`:

```json
{
  "NaravelQueue": {
    "Default": "local",
    "Stores": { "local": { "Driver": "memory" } }
  }
}
```

`Program.cs`:

```csharp
using Naravel.Queue.Dispatch;
using Naravel.Queue.Extensions;
using Naravel.Queue.Jobs;
using Naravel.Queue.Memory;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddQueue(builder.Configuration).AddMemoryDriver(builder.Configuration);
builder.Services.AddQueueWorker();
var app = builder.Build();
app.MapPost("/welcome", async (string email, IJobDispatcher jobs, CancellationToken ct) =>
{
    var id = await jobs.DispatchAsync(new SendWelcomeEmailJob(email), cancellationToken: ct);
    return Results.Accepted(value: new { id });
});
app.Run();

public sealed class SendWelcomeEmailJob : Job
{
    public string ToEmail { get; set; } = "";
    public SendWelcomeEmailJob() { }
    public SendWelcomeEmailJob(string toEmail) => ToEmail = toEmail;
    public override Task HandleAsync(JobContext context, CancellationToken ct) =>
        Task.CompletedTask;
}
```

The endpoint returns `202 Accepted` with a job id; the hosted worker consumes the job from `default`. The in-process worker and job are exercised by `The_quickstart_job_runs_on_the_memory_worker` in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Queue.Tests/DocsExampleTests.cs).
The HTTP wrapper is illustrative; the test runs the same dispatcher and hosted worker without starting Kestrel.

## Tasks

### How do I register a stable job alias?

```csharp
builder.Services.AddJob<SendWelcomeEmailJob>("mail.welcome");
```

Only registered aliases are resolved from stored messages. `The_registry_errors_carry_the_messages_in_the_guide` tests duplicate and unknown aliases.

### How do I assert dispatches without a worker?

```csharp
using Naravel.Queue.Testing;

var queue = new QueueFake();
await queue.DispatchAsync(new SendWelcomeEmailJob("ada@example.com"));
queue.AssertDispatched<SendWelcomeEmailJob>();
queue.AssertDispatchedCount<SendWelcomeEmailJob>(1);
```

`QueueFake_assertions_fail_with_the_messages_in_the_guide` exercises its dispatch assertions.

### How do I detect an unregistered job alias?

```csharp
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Naravel.Queue.Serialization;

var services = new ServiceCollection();
var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
{
    ["NaravelQueue:Default"] = "local",
    ["NaravelQueue:Stores:local:Driver"] = "memory"
}).Build();
services.AddQueue(configuration);
services.AddJob<SendWelcomeEmailJob>("mail.welcome");
using var provider = services.BuildServiceProvider();
var registry = provider.GetRequiredService<IJobTypeRegistry>();
registry.Resolve("mail.goodbye"); // throws UnknownJobTypeException
```

`The_registry_errors_carry_the_messages_in_the_guide` tests the missing-alias error.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `NaravelQueue:Default` | Empty; no connection selected | A configured connection name |
| `NaravelQueue:Stores:<name>:Driver` | None | A driver registered by an installed provider |
| `QueueWorkerOptions.Queues` | `["default"]` | Queue names polled in order |
| `QueueWorkerOptions.Concurrency` | `1` | Values below 1 run as one polling loop |
| `QueueWorkerOptions.Rest` | 1 second | Zero or positive polling delay |
| `QueueWorkerOptions.VisibilityMargin` | 10 seconds | Duration added when checking job timeout against visibility timeout |

## Testing

`Naravel.Queue.Testing.QueueFake` implements dispatch without a backend or worker. Use its dispatch assertions in application tests; use the Memory driver when testing worker execution.

## Limits and errors

- The Memory driver is process-local; pending jobs are lost when that process stops. Queue coordination locks are cooperative, non-fencing leases: a job that continues after lease loss must be idempotent or protect its own resource.
- `Naravel.Queue.Redis` is not supported on Redis Cluster. Its multi-key Lua scripts do not use a shared hash tag, so Redis can reject them with `CROSSSLOT`.
- An unknown alias throws `UnknownJobTypeException`: `Queue job type alias 'mail.goodbye' is not registered.` `JobContext.Release` with a negative delay throws `ArgumentOutOfRangeException`: `The delay cannot be negative.`
- Delivery is at-least-once; job effects should be idempotent.

The alias errors are checked by [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Queue.Tests/DocsExampleTests.cs). The Redis limitation is described in the [queue guide](https://github.com/km-arc/Naravel/blob/main/docs/en/queue.md#redis-cluster-compatibility).

## Related packages

- [Queue driver packages](https://github.com/km-arc/Naravel/blob/main/docs/en/queue.md#packages)
- [Queue coordination guide](https://github.com/km-arc/Naravel/blob/main/docs/en/queue-coordination.md)
- [Queue guide](https://github.com/km-arc/Naravel/blob/main/docs/en/queue.md)
