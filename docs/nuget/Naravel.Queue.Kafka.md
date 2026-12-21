# Naravel.Queue.Kafka

[![NuGet](https://img.shields.io/nuget/v/Naravel.Queue.Kafka.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Queue.Kafka)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Queue.Kafka.svg)](https://www.nuget.org/packages/Naravel.Queue.Kafka)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

Kafka queue provider for Naravel.Queue, built on Confluent.Kafka.

| Package | Needs | Providers |
|---|---|---|
| `dotnet add package Naravel.Queue.Kafka` | `Naravel.Queue` | Driver `kafka` |

## Quick start

`appsettings.json`:

```json
{
  "NaravelQueue": {
    "Default": "kafka",
    "Stores": {
      "kafka": {
        "Driver": "kafka",
        "BootstrapServers": "localhost:9092",
        "GroupId": "netqueue-workers"
      }
    }
  }
}
```

`Program.cs`:

```csharp
using Naravel.Queue.Extensions;
using Naravel.Queue.Kafka;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddQueue(builder.Configuration).AddKafkaDriver(builder.Configuration);
builder.Services.AddQueueWorker();
var app = builder.Build();
app.Run();
```

Illustrative: the quick start requires a reachable Kafka broker. The page-backed test reads this JSON, registers the real Kafka provider and builds the service provider without sending a record.

## Tasks

### How do I choose the consumer group?

Set `GroupId`; each queue uses `<GroupId>-<queue>`. The default is `netqueue-workers`.

### How do I retry with backoff?

Kafka does not apply retry delay: `ReleaseAsync(message, delay)` ignores the delay and produces the job again immediately, and the existing Kafka tests prove a later record is not blocked by it.

### How do I monitor queue size?

Kafka reports `Ready = -1`, `Delayed = 0` and `Reserved = null`. Use Kafka consumer-group lag tooling for a broker-side approximation.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `NaravelQueue:Default` | Not configured | A configured Kafka store |
| `NaravelQueue:Stores:<name>:Driver` | Not configured | `kafka` |
| `NaravelQueue:Stores:<name>:BootstrapServers` | Not configured | Required broker address |
| `NaravelQueue:Stores:<name>:GroupId` | `netqueue-workers` | Consumer-group prefix |

## Testing

Unit tests cover configuration binding and delayed-delivery rejection without a broker. Kafka-gated tests use `NARAVEL_TEST_KAFKA` and run in the provider integration job.

## Limits and errors

- Kafka does not support delayed delivery. A dispatch with `DelayFor` or `RunAt` throws `NotSupportedException`. Its beginning is built at runtime with the message ID, queue and availability time; the fixed text is `Kafka reads a partition in order, so one delayed record would block every record behind it. Dispatch without DelayFor/RunAt, or use a store whose driver supports delay (Redis, Database, RabbitMQ). See PDR-012a.` See [KafkaQueueDriver.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Queue.Kafka/KafkaQueueDriver.cs):132-134.
- A retry with backoff is delivered immediately; the supplied delay is ignored. Use Redis, Database or RabbitMQ when delayed retry is required.
- Kafka reservations are represented by reservation IDs and offset commits. Ack, release and fail commit or remove only the current reservation in the driver's offset tracker. Broker redelivery and partition ownership differ from Redis/Database reclaim.
- Kafka provides no reserved count and reports `Ready = -1`; use consumer-group lag tooling rather than `SizeAsync` for Kafka depth.

## Related packages

- [`Naravel.Queue`](https://www.nuget.org/packages/Naravel.Queue) provides the queue contract and worker.
- [`Naravel.Queue.Redis`](https://www.nuget.org/packages/Naravel.Queue.Redis) and [`Naravel.Queue.Database`](https://www.nuget.org/packages/Naravel.Queue.Database) support delayed jobs.

See the [Queue guide](https://github.com/km-arc/Naravel/blob/main/docs/en/queue.md) and [Kafka source](https://github.com/km-arc/Naravel/tree/main/src/Naravel.Queue.Kafka).
