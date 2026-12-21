# Naravel.Notifications.Queue

[![NuGet](https://img.shields.io/nuget/v/Naravel.Notifications.Queue.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Notifications.Queue)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Notifications.Queue.svg)](https://www.nuget.org/packages/Naravel.Notifications.Queue)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

Queued notification payload adapter for Naravel.Queue workers.

| Package | Needs | Providers |
|---|---|---|
| `dotnet add package Naravel.Notifications.Queue` | `Naravel.Notifications` and `Naravel.Queue` | Any registered queue driver |

## Quick start

`appsettings.json`:

```json
{
  "NaravelQueue": {
    "Default": "notify-docs",
    "Stores": { "notify-docs": { "Driver": "memory" } }
  }
}
```

`Program.cs`:

```csharp
using Naravel.Notifications.Queue;
using Naravel.Queue.Extensions;
using Naravel.Queue.Memory;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddQueue(builder.Configuration).AddMemoryDriver(builder.Configuration);
builder.Services.AddNaravelNotificationQueue();
builder.Services.AddQueuedNotification<InvoicePayload>("invoice.ready",
    (payload, scope, ct) => scope.GetRequiredService<INotificationSender>()
        .SendAsync(new User(payload.Email), new InvoiceReady(payload.InvoiceId), ["mail"], ct));
builder.Services.AddQueueWorker();
var app = builder.Build();

app.MapPost("/invoice/{id:int}", async (
    int id,
    INotificationQueue notifications,
    CancellationToken ct) =>
{
    await notifications.QueueAsync("invoice.ready", new InvoicePayload("ada@example.com", id), ct);
    return Results.Accepted();
});
app.Run();
```

The memory-backed page test queues and runs the handler. The queue stores an alias and JSON payload, never the notification or recipient object.

## Tasks

### How do I choose the queue connection?

Configure placement on registration:

```csharp
services.AddNaravelNotificationQueue(options =>
{
    options.Connection = "notify";
    options.Queue = "notifications";
});
```

The options both default to the queue module's defaults.

### How do I use source-generated JSON metadata?

Register the payload with `JsonTypeInfo<TPayload>`:

```csharp
services.AddQueuedNotification(
    "invoice.ready",
    InvoicePayloadJsonContext.Default.InvoicePayload,
    (payload, scope, ct) => Task.CompletedTask);
```

This overload avoids reflection for trimming and Native AOT.

### How do I test the handler?

Use `Naravel.Queue.Memory`, add the queue worker and call `INotificationQueue.QueueAsync`. The package test waits for the handler to receive the deserialized payload.

## Configuration

| Key / option | Default | Valid values |
|---|---|---|
| `NaravelQueue:Default` | Not configured | A configured queue connection |
| `NaravelQueue:Stores:<name>:Driver` | Not configured | `memory` or another queue driver |
| `NotificationQueueOptions.Connection` | `null` | The queue default connection |
| `NotificationQueueOptions.Queue` | `null` | The queue `default` queue |

## Testing

Use `Naravel.Queue.Memory` to run the queued handler without a broker. The handler receives the deserialized payload and its scoped service provider.

## Limits and errors

- Delivery is at-least-once. A worker that stops after the handler succeeds but before acknowledgment can run it again.
- Queueing an unregistered alias throws `InvalidOperationException`: `No queued notification is registered under the alias 'invoice.ready'. Register it with AddQueuedNotification.` See [QueuedNotificationRegistry.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Notifications.Queue/QueuedNotificationRegistry.cs):25-29.
- A payload of another registered type throws `ArgumentException`: `The alias 'invoice.ready' was registered for payload type InvoicePayload, not String.` See [QueuedNotificationDispatcher.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Notifications.Queue/QueuedNotificationDispatcher.cs):16-20.
- Registering one alias twice throws `InvalidOperationException`: `The queued notification alias 'invoice.ready' is registered more than once.` See [QueuedNotificationRegistry.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Notifications.Queue/QueuedNotificationRegistry.cs):20.
- An empty stored payload throws `InvalidOperationException`: `The stored payload for 'invoice.ready' is empty.` See [NotificationQueueServiceCollectionExtensions.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Notifications.Queue/NotificationQueueServiceCollectionExtensions.cs):65-66.
- Never rename an alias while jobs using it remain queued.

## Related packages

- [`Naravel.Notifications`](https://www.nuget.org/packages/Naravel.Notifications) provides typed channel delivery.
- [`Naravel.Queue`](https://www.nuget.org/packages/Naravel.Queue) provides jobs and workers.
- [`Naravel.Queue.Memory`](https://www.nuget.org/packages/Naravel.Queue.Memory) provides the in-process test driver.

See the [Notifications guide](https://github.com/km-arc/Naravel/blob/main/docs/en/notifications.md) and [package source](https://github.com/km-arc/Naravel/tree/main/src/Naravel.Notifications.Queue).
