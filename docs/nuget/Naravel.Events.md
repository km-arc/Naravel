# Naravel.Events

[![NuGet](https://img.shields.io/nuget/v/Naravel.Events)](https://www.nuget.org/packages/Naravel.Events)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)

Typed asynchronous event dispatch with ordered DI listeners, stop propagation, and an optional queue adapter.

## Install

| Package | Needs | Providers |
|---|---|---|
| `Naravel.Events` | .NET 10; dependency injection abstractions | Optional `Naravel.Events.Queue` for queued listeners |

## Quick start

There is no JSON configuration section; register the dispatcher and listeners in `Program.cs`:

```csharp
using Naravel.Events;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelEvents();
builder.Services.AddSingleton<AuditLog>();
builder.Services.AddScoped<IEventListener<OrderPaid>, WriteAuditLine>();
var app = builder.Build();
app.MapPost("/orders/{id}/pay", async (string id, IEventDispatcher events, CancellationToken ct) =>
{
    await events.DispatchAsync(new OrderPaid(id, 42m), ct);
    return Results.Ok($"Order {id} paid");
});
app.Run();

public sealed record OrderPaid(string OrderId, decimal Total);
public sealed class WriteAuditLine : IEventListener<OrderPaid>
{
    private readonly AuditLog _log;
    public WriteAuditLine(AuditLog log) => _log = log;
    public Task HandleAsync(OrderPaid evt, EventDispatchContext context, CancellationToken ct = default)
    {
        _log.Lines.Add($"audit: order {evt.OrderId} paid, total {evt.Total}");
        return Task.CompletedTask;
    }
}
public sealed class AuditLog { public List<string> Lines { get; } = []; }
```

After dispatch completes, the listener has run and the endpoint returns `Order 7 paid`. `The_quickstart_dispatches_to_the_registered_listener` exercises this registration and dispatch.
The HTTP wrapper is illustrative; the test resolves the listener through the dispatcher in a service scope.

## Tasks

### How do I stop later listeners from running?

```csharp
public Task HandleAsync(OrderPaid evt, EventDispatchContext context, CancellationToken ct = default)
{
    if (evt.Total > 100_000m) context.Stop();
    return Task.CompletedTask;
}
```

`Stop_skips_the_listeners_registered_after_it` verifies propagation stops for the large order.

### How do I test dispatch without running listeners?

```csharp
using Naravel.Events.Testing;

var events = new EventFake();
await new CheckoutService(events).PayAsync("order-7", 42m);
events.AssertDispatched<OrderPaid>(1);
```

`EventFake_records_the_dispatched_event` runs this pattern.

### How do I queue a listener?

```csharp
services.AddNaravelEventsQueue();
services.AddQueuedEventListener<OrderPaid, SendReceipt>("order-paid.receipt");
```

Install `Naravel.Events.Queue` first. The complete test `Inline_listener_runs_before_dispatch_returns_and_queued_listener_runs_on_the_worker` runs this registration with the Memory queue.

## Dispatch behavior

- `IEventDispatcher` dispatches to listeners registered for the exact event type.
- DI listeners run in registration order; callbacks registered with `Listen` run after DI listeners, also in registration order.
- A listener can call `EventDispatchContext.Stop()` to skip later listeners.
- Dispatch awaits every listener it reaches. Cancellation is propagated, and a listener exception stops the dispatch and reaches the caller.
- `IEventDispatcher.Listen<TEvent>(callback)` adds a callback to the current scope and returns an `IDisposable` that removes it.
- Register `Naravel.Events.Queue` only when a listener should run through the queue worker.

## Testing

`Naravel.Events.Testing.EventFake` records dispatched event values and supports type/count assertions and `Reset`. It does not execute listeners, so use the real dispatcher for listener behavior.
The fake replaces only `IEventDispatcher`; it does not provide a test of listener ordering or queue execution.

## Limits and errors

- Dispatch is awaited: listeners run in registration order, and the first listener exception reaches the caller and stops later listeners.
- A queued listener requires the optional queue adapter and an explicit alias registration.
- `EventFake.AssertDispatched<OrderPaid>()` when none was recorded throws `InvalidOperationException`: `No OrderPaid event was dispatched.`

The fake's message is implemented in [EventFake.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Events/Testing/EventFake.cs) and exercised by [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Events.Tests/DocsExampleTests.cs).

## Related packages

- [Naravel.Events.Queue](https://github.com/km-arc/Naravel/blob/main/docs/nuget/Naravel.Events.Queue.md)
- [Events guide](https://github.com/km-arc/Naravel/blob/main/docs/en/events.md)
