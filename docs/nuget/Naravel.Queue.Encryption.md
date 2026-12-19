# Naravel.Queue.Encryption

[![NuGet](https://img.shields.io/nuget/v/Naravel.Queue.Encryption.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Queue.Encryption)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Queue.Encryption.svg)](https://www.nuget.org/packages/Naravel.Queue.Encryption)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

Optional Naravel.Queue adapter that encrypts the payload of jobs marked IShouldBeEncrypted with ASP.NET Core Data Protection. Unmarked jobs keep the existing wire format.

| Package | Needs | Providers |
|---|---|---|
| `dotnet add package Naravel.Queue.Encryption` | `Naravel.Encryption`, `Naravel.Queue`, and a queue driver package | ASP.NET Core Data Protection |

## What you get

- **Opt in per job.** Only classes that implement `IShouldBeEncrypted` are stored encrypted; every other job keeps the existing wire format.
- **ASP.NET Core Data Protection does the work.** Naravel adds no cryptography of its own.
- **Never plaintext where it is registered.** A marked job is neither sent nor run as plaintext by an application that registered the package.
- **Undecryptable jobs fail normally.** They take the usual retry and failed-job path, and the error says to check the shared key ring and application name first.

## Quick start

Illustrative: the shared key-ring path is deployment-specific. The test suite uses an ephemeral in-memory Data Protection provider.

```json
{
  "NaravelQueue": {
    "Default": "local",
    "Stores": { "local": { "Driver": "memory" } }
  }
}
```

```csharp
using Microsoft.AspNetCore.DataProtection;
using Naravel.Queue.Dispatch;
using Naravel.Queue.Encryption;
using Naravel.Queue.Extensions;
using Naravel.Queue.Jobs;
using Naravel.Queue.Memory;

var builder = WebApplication.CreateBuilder(args);
// AddMemoryDriver comes from Naravel.Queue.Memory, which this package does not install: use the driver package you already have
// AddQueue goes first: the encryption wraps the job serializer that it registers
builder.Services.AddQueue(builder.Configuration).AddMemoryDriver(builder.Configuration);
builder.Services.AddDataProtection()                                                      // the same key ring and application name in every producer and worker
    .SetApplicationName("my-shop")
    .PersistKeysToFileSystem(new DirectoryInfo("/shared/keys"));
builder.Services.AddNaravelQueueEncryption();
builder.Services.AddJob<ChargeCard>("charge-card");
builder.Services.AddQueueWorker();
var app = builder.Build();

app.MapPost("/charges", async (IJobDispatcher dispatcher) =>
{
    await dispatcher.DispatchAsync(new ChargeCard { CardNumber = "4242424242424242" });
    return Results.Accepted();
});

app.Run();

public sealed class ChargeCard : Job, IShouldBeEncrypted
{
    public string CardNumber { get; set; } = "";

    public override Task HandleAsync(JobContext context, CancellationToken cancellationToken) =>
        Task.CompletedTask;                                                               // your work goes here
}
```

Expected result: the job payload uses the `naravel:enc:v1:` envelope and does not contain the plaintext card number.

## Configuration

This package reads no JSON configuration keys. Configure the option through the `AddNaravelQueueEncryption` delegate.

| Option | Default | Valid values |
|---|---|---|
| `QueueEncryptionOptions.AcceptPlaintextForMarkedJobs` | `false` | `true` or `false`; `true` is intended only for a migration window |

## Testing

The tests use `EphemeralDataProtectionProvider` and the Memory queue. `A_charge_card_job_is_stored_as_an_envelope_and_reads_back` and `A_worker_reads_the_job_only_when_it_shares_the_key_ring` in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Queue.Encryption.Tests/DocsExampleTests.cs) exercise the examples.

## Limits and errors

Register `AddNaravelQueueEncryption` in every producer and worker. They must share a Data Protection key ring and application name. A payload that cannot be decrypted throws `DecryptException`: `A queued job payload could not be decrypted. First check that this worker and the application that queued the job share the same Data Protection key ring and application name; then check that the payload was not altered and that every worker runs a version that understands the envelope.` A marked plaintext job is refused by default.

Calling the registration before `AddQueue` throws `InvalidOperationException`: `No IJobSerializer is registered. Call AddQueue before AddNaravelQueueEncryption.`

## Related packages

| Package | Adds |
|---|---|
| [`Naravel.Encryption`](https://www.nuget.org/packages/Naravel.Encryption) | The `Encrypt` and `Decrypt` facade over Data Protection |
| [`Naravel.Queue`](https://www.nuget.org/packages/Naravel.Queue) | Jobs, retries and the background worker whose payloads this package encrypts |

## Learn more

- Encryption: [English guide](https://github.com/km-arc/Naravel/blob/main/docs/en/encryption.md)
- Queue: [English guide](https://github.com/km-arc/Naravel/blob/main/docs/en/queue.md)
- [Changelog](https://github.com/km-arc/Naravel/blob/main/CHANGELOG.md) · [Source and issues](https://github.com/km-arc/Naravel) · MIT license

Part of [Naravel](https://github.com/km-arc/Naravel): Laravel's names, .NET's type system. All Naravel packages share one version.
