# Naravel.Queue.RabbitMQ

[![NuGet](https://img.shields.io/nuget/v/Naravel.Queue.RabbitMQ.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Queue.RabbitMQ)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Queue.RabbitMQ.svg)](https://www.nuget.org/packages/Naravel.Queue.RabbitMQ)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

RabbitMQ queue driver for Naravel.Queue - delayed jobs via per-message TTL + dead-lettering, no plugin required.

| Package | Needs | Providers |
|---|---|---|
| `dotnet add package Naravel.Queue.RabbitMQ` | `Naravel.Queue` | RabbitMQ |

## What you get

- **Delayed jobs without a plugin.** A delay is a per-message TTL on a delay queue that dead-letters back to the ready queue.
- **Failed jobs stay on the broker.** Jobs that ran out of attempts go to `netqueue.failed.<queue>`.
- **Manual acknowledgement.** A message is acknowledged on the channel that delivered it, after the job ends.
- **A retry or a failed job is never lost.** Its replacement message is published and confirmed by the broker before the original is acknowledged, so a stop in between duplicates the job instead of losing it.
- **A bounded redelivery.** On a quorum queue, a message that exceeds `DeliveryLimit` is dead-lettered to `netqueue.failed.<queue>` and kept for inspection.

## Quick start

Illustrative: run a local RabbitMQ broker and configure it with credentials that broker accepts. Provider integration tests are service-gated locally and run in CI's `Provider integration tests` job.

```json
{
  "NaravelQueue": {
    "Default": "rabbit",
    "Stores": {
      "rabbit": { "Driver": "rabbitmq", "HostName": "localhost", "Port": "5672" }
    }
  }
}
```

```csharp
using Naravel.Queue.Extensions;
using Naravel.Queue.Dispatch;
using Naravel.Queue.Jobs;
using Naravel.Queue.RabbitMQ;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddQueue(builder.Configuration).AddRabbitMqDriver(builder.Configuration);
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

Expected result: `POST /welcome` publishes a job for the worker. The broker owns crash redelivery; a job can run more than once.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `NaravelQueue:Default` | Empty; configure a store name | A configured queue store |
| `NaravelQueue:Stores:<name>:Driver` | None | `rabbitmq` |
| `NaravelQueue:Stores:<name>:HostName` | `localhost` | RabbitMQ host |
| `NaravelQueue:Stores:<name>:Port` | `5672` | Integer port |
| `NaravelQueue:Stores:<name>:UserName`, `Password`, `VirtualHost` | Unset by Naravel | Strings accepted by the broker/client |
| `NaravelQueue:Stores:<name>:QueueType` | `Classic` | `Classic` or `Quorum` (case-insensitive) |
| `NaravelQueue:Stores:<name>:DeliveryLimit` | Unset | Integer at least 1; only with `QueueType: Quorum` |

These settings are read in [RabbitMqQueueDriver.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Queue.RabbitMQ/RabbitMqQueueDriver.cs). Keep credentials outside committed configuration.

## Testing

Use `QueueFake` for job dispatch assertions without a broker; the core example is in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Queue.Tests/DocsExampleTests.cs). RabbitMQ publish/ack integration tests run in CI's `Provider integration tests` job.

## Limits and errors

Classic queues support priorities; quorum queues do not. RabbitMQ fixes the queue type at declaration, so switching types requires replacing the existing queue. Delayed messages use per-message TTL and dead-lettering; a long-delay message at the head can delay shorter ones behind it. Broker crash redelivery is at-least-once and is owned by RabbitMQ (AV-012 does not apply to broker-managed redelivery).

`DeliveryLimit` below 1 throws `ArgumentOutOfRangeException`: `The delivery limit must be at least 1.` Setting it for a classic queue throws `ArgumentException`: `A delivery limit needs the quorum queue type.`

## Related packages

| Package | Adds |
|---|---|
| [`Naravel.Queue`](https://www.nuget.org/packages/Naravel.Queue) | Jobs, retries with backoff, chaining, batching and the background worker |

## Learn more

- Queue: [English guide](https://github.com/km-arc/Naravel/blob/main/docs/en/queue.md)
- [Changelog](https://github.com/km-arc/Naravel/blob/main/CHANGELOG.md) · [Source and issues](https://github.com/km-arc/Naravel) · MIT license

Part of [Naravel](https://github.com/km-arc/Naravel): Laravel's names, .NET's type system. All Naravel packages share one version.
