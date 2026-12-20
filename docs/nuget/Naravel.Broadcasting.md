# Naravel.Broadcasting

[![NuGet](https://img.shields.io/nuget/v/Naravel.Broadcasting.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Broadcasting)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Broadcasting.svg)](https://www.nuget.org/packages/Naravel.Broadcasting)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

Typed real-time broadcasting over SignalR with named channels, authorization rules, presence, and a test fake.

| Package | Needs | Providers |
|---|---|---|
| `dotnet add package Naravel.Broadcasting` | `Naravel.Foundation`, `Naravel.Events`, `Naravel.Cache` and the `Microsoft.AspNetCore.App` shared framework | `signalr` (default), `log`, `null` |

## Quick start

`appsettings.json`:

```json
{
  "Broadcasting": {
    "Default": "signalr",
    "Stores": { "signalr": { "Driver": "signalr" } }
  }
}
```

`Program.cs`:

```csharp
using Naravel.Broadcasting;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelBroadcasting(builder.Configuration);
var app = builder.Build();

app.MapNaravelBroadcasting("/hubs/broadcast");
app.MapPost("/announce", async (string text, IBroadcaster broadcaster, CancellationToken ct) =>
{
    await broadcaster.BroadcastAsync(new Announcement(text), ct);
    return Results.Accepted();
});
app.Run();

public sealed record Announcement(string Text) : IBroadcastable
{
    public IEnumerable<string> Channels() => ["news"];
}
```

Connect a SignalR client to `/hubs/broadcast`, call `Subscribe("news")`, then post `/announce?text=hello`. The response is `202 Accepted`; the client receives `Announcement` with `Text` equal to `hello`. `tests/Naravel.Broadcasting.Tests/DocsExampleTests.cs` runs this flow with TestServer.

## Tasks

### How do I broadcast when an event is dispatched?

`AddBroadcastOn<TEvent>()` opts a specific `IBroadcastable` event into the Events dispatcher:

```csharp
services.AddNaravelEvents();
services.AddNaravelBroadcasting(configuration);
services.AddBroadcastOn<OrderShipped>();
```

The fake-backed listener test in `DocsExampleTests.cs` covers these registrations.

### How do I authorize a private channel?

Register a rule for the channel pattern. The authenticated SignalR user and the route value are passed to the delegate:

```csharp
services.AddNaravelBroadcasting(configuration,
    options => options.Channels.Authorize("private-orders.{id}",
        (user, id) => user.FindFirst("order")?.Value == id));
```

The TestServer authorization test covers an allowed and a refused order.

### How do I test a broadcast without SignalR?

Use `BroadcastFake` from `Naravel.Broadcasting.Testing`:

```csharp
var fake = new BroadcastFake();
await fake.BroadcastAsync(new OrderShipped(7, "DHL"));
fake.AssertBroadcast(message => message.Channels.Contains("private-orders.7"));
```

The fake records the broadcast without opening a connection.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `Broadcasting:Default` | `signalr` | `signalr`, `log`, `null`, or a registered driver name |
| `Broadcasting:Stores:<name>:Driver` | Not configured | `signalr`, `log`, or `null` |
| `Broadcasting:PresenceEntryTtl` | `00:01:30` | A `TimeSpan`; presence needs at least 3 seconds |

Channel rules are delegates and are registered in code, not configuration.

## Testing

`BroadcastFake` implements `IBroadcaster`; register it in place of the real broadcaster, then assert the recorded event, channels, and count. The package's docs tests also exercise the SignalR hub and authorization through TestServer.

## Limits and errors

- Delivery is inline and at most once. There is no replay or durable queue; offline clients miss messages. Multiple app instances need a SignalR backplane configured by the host.
- Private and presence channels require an authenticated user and an allowing rule. A refused `Subscribe` throws `HubException` with the exact message `Subscription denied.` Presence is process-local without a cache store and a shared lock; Memcached does not provide the lock required for shared presence.
- The package does not configure authentication. Public channels need no rule; the host's SignalR authentication must establish `Context.User` for protected channels.
- `BroadcastAs()` defaults to the event type name and `BroadcastWith()` defaults to the event itself. Channel names are limited to 128 ASCII letters, digits, `_`, `.`, `:` or `-`.
- Presence entries refresh every third of `PresenceEntryTtl`; a crashed connection expires within that lifetime, without a `MemberLeft` event. A TTL under 3 seconds makes presence unavailable; the log message is `BroadcastingOptions.PresenceEntryTtl must be at least 3 seconds.`
- An unknown driver throws `DriverNotRegisteredException`; configure one of the built-in drivers or register a driver under that name.

## Related packages

- [`Naravel.Events`](https://www.nuget.org/packages/Naravel.Events) dispatches typed events that can opt into broadcasting.
- [`Naravel.Cache`](https://www.nuget.org/packages/Naravel.Cache) and [`Naravel.Cache.Redis`](https://www.nuget.org/packages/Naravel.Cache.Redis) provide shared cache and lock services for presence.

See the [Broadcasting guide](https://github.com/km-arc/Naravel/blob/main/docs/en/broadcasting.md) and [package source](https://github.com/km-arc/Naravel/tree/main/src/Naravel.Broadcasting).

Part of [Naravel](https://github.com/km-arc/Naravel). All Naravel packages share one version.
