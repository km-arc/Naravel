# Naravel.Queue.File

[![NuGet](https://img.shields.io/nuget/v/Naravel.Queue.File.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Queue.File)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Queue.File.svg)](https://www.nuget.org/packages/Naravel.Queue.File)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

File-based queue driver for Naravel.Queue - durable, zero external services required, JSON files on disk.

| Package | Needs | Providers |
|---|---|---|
| `dotnet add package Naravel.Queue.File` | `Naravel.Queue` | Local filesystem |

## What you get

- **Durable with no service to run.** Jobs are JSON files that survive a restart and can be inspected by opening the folder; a good fit for one machine or a small app.
- **One folder per state.** Each queue has `pending`, `reserved`, `failed` and `quarantine` directories under the `Path`.
- **Atomic writes and safe quarantine.** Completed jobs are placed with a same-volume temporary file and atomic move. Corrupt pending or expired reserved records are moved to quarantine, never read as jobs again, and never logged with their payload.
- **A queue name is its folder name.** Use ASCII letters, digits, `_` and `-`, and `.` only between two other characters (`emails`, `high-priority`, `mail.high`). Any other name throws an `ArgumentException` before a folder is made, so no name can leave the `Path` and no name is changed into another one. The Windows device names (`con`, `nul`, `aux`, `com1`, `lpt1` and the like, in any letter case and with any extension) are rejected on every host, so a name that works on Linux also works on Windows. A file system that ignores letter case (Windows, and macOS by default) still treats `Emails` and `emails` as one folder, so choose names that differ by more than letter case.
- **Two workers cannot take one job.** A reservation moves the file from `pending` to `reserved`, which is effectively atomic on a single volume.
- **Priorities and delays.** File names sort higher priority first, and a job that is not due yet is skipped.
- **Fenced reservations.** A worker that outlives its visibility timeout cannot acknowledge the copy that another worker now owns; the job simply runs a second time.

## Quick start

Illustrative: the configured path is created on disk; the same registration is verified by `The_file_driver_quickstart_registers_its_configured_path` in the Queue documentation tests.

```json
{
  "NaravelQueue": {
    "Default": "disk",
    "Stores": {
      "disk": {
        "Driver": "file",
        "Path": "storage/queue",
        "VisibilityTimeoutSeconds": "300",
        "QuarantineMaxBytes": "104857600",
        "QuarantineRetentionDays": "30"
      }
    }
  }
}
```

```csharp
using Naravel.Queue.Extensions;
using Naravel.Queue.Dispatch;
using Naravel.Queue.File;
using Naravel.Queue.Jobs;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddQueue(builder.Configuration).AddFileDriver(builder.Configuration);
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

Expected result: `POST /welcome` queues the job as a file under `storage/queue`; a worker can consume it, including after a restart.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `NaravelQueue:Default` | Empty; configure a store name | A configured queue store |
| `NaravelQueue:Stores:<name>:Driver` | None | `file` |
| `NaravelQueue:Stores:<name>:Path` | `storage/netqueue/<name>` | A filesystem path |
| `NaravelQueue:Stores:<name>:VisibilityTimeoutSeconds` | `300` | Positive number of seconds |
| `NaravelQueue:Stores:<name>:QuarantineMaxBytes` | `104857600` | Positive byte count |
| `NaravelQueue:Stores:<name>:QuarantineRetentionDays` | `30` | Positive integer number of days |

These settings are read by [ServiceCollectionExtensions.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Queue.File/ServiceCollectionExtensions.cs).

## Testing

The file driver is tested using isolated temporary directories and a fake clock in [FileDriverTimeoutAndCancellationTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Queue.Tests/FileDriverTimeoutAndCancellationTests.cs). Use `QueueFake` for application code that should not touch the filesystem; its dispatch assertions are exercised in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Queue.Tests/DocsExampleTests.cs).

## Limits and errors

`VisibilityTimeoutSeconds` must be positive; direct construction throws `ArgumentOutOfRangeException`: `The visibility timeout must be greater than zero.` A `disk` store configured with `VisibilityTimeoutSeconds` set to `0` throws `InvalidOperationException`: `The File queue store 'disk' has VisibilityTimeoutSeconds '0', which is not greater than zero. Set it above the longest job; the default is 300.` Configured quarantine size and retention must also be positive. The file driver does not create schema or require a broker.

`Path` is the directory that holds the store's JSON files; failed jobs are kept in memory unless you register a persistent failed-job store.

`QuarantineMaxBytes` (default 104857600) caps total quarantine bytes per queue, and `QuarantineRetentionDays` (default 30) removes old entries during quarantine operations or `ListQuarantinedAsync`; both values must be positive. When space is needed, oldest entries are deleted first. A single record larger than the cap is retained alone to preserve it. The operator methods `ListQuarantinedAsync`, `RequeueQuarantinedAsync` and `PurgeQuarantineAsync` are available on `FileQueueDriver`; listing returns file names only, requeue accepts a valid or repaired record, and purge returns the number of files removed. Retention is lazy; no background cleanup service is added.

## Related packages

| Package | Adds |
|---|---|
| [`Naravel.Queue`](https://www.nuget.org/packages/Naravel.Queue) | Jobs, retries with backoff, chaining, batching and the background worker |

## Learn more

- Queue: [English guide](https://github.com/km-arc/Naravel/blob/main/docs/en/queue.md)
- [Changelog](https://github.com/km-arc/Naravel/blob/main/CHANGELOG.md) · [Source and issues](https://github.com/km-arc/Naravel) · MIT license

Part of [Naravel](https://github.com/km-arc/Naravel): Laravel's names, .NET's type system. All Naravel packages share one version.
