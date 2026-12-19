# Naravel.Queue.Memory

[![NuGet](https://img.shields.io/nuget/v/Naravel.Queue.Memory.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Queue.Memory)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Queue.Memory.svg)](https://www.nuget.org/packages/Naravel.Queue.Memory)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

In-process "memory" queue driver for Naravel.Queue - zero dependencies, ideal for tests and local development.

| Package | Needs | Providers |
|---|---|---|
| `dotnet add package Naravel.Queue.Memory` | `Naravel.Queue` | In-process memory |

## What you get

- **Asynchronous, not inline.** Dispatch queues the job and the worker runs it, unlike Laravel's `sync` driver.
- **Priorities and delays.** Jobs come out by priority, and a job that is not due yet waits.
- **Zero dependencies.** It adds nothing to `Naravel.Queue`.
- **State per store name.** Each store name keeps its own jobs, so two stores in one process never mix them.

## Quick start

The worker flow is exercised by `The_quickstart_job_runs_on_the_memory_worker` in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Queue.Tests/DocsExampleTests.cs).

```json
{
  "NaravelQueue": {
    "Default": "local",
    "Stores": { "local": { "Driver": "memory" } }
  }
}
```

Illustrative: the quick start uses a single-process Memory queue; its registration and worker flow are tested in the Queue documentation examples.

```csharp
using Naravel.Queue.Dispatch;
using Naravel.Queue.Extensions;
using Naravel.Queue.Jobs;
using Naravel.Queue.Memory;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddQueue(builder.Configuration).AddMemoryDriver(builder.Configuration);
builder.Services.AddJob<SendWelcomeEmail>("mail.welcome");
builder.Services.AddQueueWorker();
var app = builder.Build();

app.MapPost("/welcome", async (IJobDispatcher dispatcher) =>
{
    await dispatcher.DispatchAsync(new SendWelcomeEmail());
    return Results.Accepted();
});

app.Run();

public sealed class SendWelcomeEmail : Job
{
    public override Task HandleAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}
```

Expected result: `POST /welcome` queues the job and the in-process worker can process it.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `NaravelQueue:Default` | Empty; configure a store name | A configured queue store |
| `NaravelQueue:Stores:<name>:Driver` | None | `memory` |
| `NaravelQueue:Stores:<name>:VisibilityTimeoutSeconds` | `300` | Positive number of seconds |

`AddMemoryDriver` reads the visibility timeout and uses the store name to isolate state; see [MemoryQueueDriver.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Queue.Memory/MemoryQueueDriver.cs).

## Testing

`MemoryQueueDriver` is the package's in-process test double. The quickstart test starts the worker and verifies the dispatched job runs; `QueueFake` is available for tests that only need to assert dispatch without a worker.

## Limits and errors

Jobs are lost when the process stops and are not shared with other processes. Each store name has separate in-process state. A `local` store configured with `VisibilityTimeoutSeconds` set to `0` throws `InvalidOperationException` when resolved: `The Memory queue store 'local' has VisibilityTimeoutSeconds '0', which is not greater than zero. Set it above the longest job; the default is 300.`

## Related packages

| Package | Adds |
|---|---|
| [`Naravel.Queue`](https://www.nuget.org/packages/Naravel.Queue) | Jobs, retries with backoff, chaining, batching and the background worker |
| [`Naravel.Queue.File`](https://www.nuget.org/packages/Naravel.Queue.File) | JSON files on disk: durable, no external service |
| [`Naravel.Queue.Redis`](https://www.nuget.org/packages/Naravel.Queue.Redis) | Redis driver for jobs that must run on another machine |

## Learn more

- Queue: [English guide](https://github.com/km-arc/Naravel/blob/main/docs/en/queue.md)
- [Changelog](https://github.com/km-arc/Naravel/blob/main/CHANGELOG.md) · [Source and issues](https://github.com/km-arc/Naravel) · MIT license

Part of [Naravel](https://github.com/km-arc/Naravel): Laravel's names, .NET's type system. All Naravel packages share one version.
