# Naravel.Notifications

[![NuGet](https://img.shields.io/nuget/v/Naravel.Notifications.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Notifications)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Notifications.svg)](https://www.nuget.org/packages/Naravel.Notifications)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

Typed notifications delivered through explicitly named channels, with a fake for tests.

| Package | Needs | Providers |
|---|---|---|
| `dotnet add package Naravel.Notifications` | No other Naravel package | Built-in `log`, registered class or delegate channels |

## Quick start

This package has no configuration keys; the empty JSON object is shown to make that explicit:

```json
{}
```

`Program.cs`:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Naravel.Notifications;

var services = new ServiceCollection();
services.AddLogging();
services.AddNaravelNotifications();
services.AddLogNotificationChannel<InvoiceReady>();
using var provider = services.BuildServiceProvider();

await provider.GetRequiredService<INotificationSender>()
    .SendAsync(new User("ada@example.com"), new InvoiceReady(7), ["log"]);

public sealed record User(string Email);
public sealed record InvoiceReady(int InvoiceId);
```

The send completes through the `log` channel. The channel logs the notification and recipient type names only, never their contents.
The package is code-first: the caller chooses the channel names on each send; no preference or default channel is inferred from the recipient.

## Tasks

### How do I add an application channel?

Register a delegate for the notification type and a stable channel name:

```csharp
string? delivery = null;
services.AddNotificationChannel<InvoiceReady>("sms", (context, notification, _) =>
{
    delivery = $"{context.GetRecipient<User>().Email}:{notification.InvoiceId}";
    return Task.CompletedTask;
});
```

The docs test verifies that the typed notification and recipient reach a delegate channel.

### How do I test without delivering?

Use `NotificationFake` from `Naravel.Notifications.Testing`:

```csharp
var fake = new NotificationFake();
await fake.SendAsync(new User("ada@example.com"), new InvoiceReady(7), ["mail"]);
fake.AssertSent<InvoiceReady>();
```

The fake records the requested notification and channel names but runs no channel.

### What happens if one channel fails?

The failed channel stops later delivery, and the exception reports which channel failed and which channels already completed:

```csharp
try
{
    await notifications.SendAsync(user, notification, ["log", "sms"], ct);
}
catch (NotificationDeliveryException error)
{
    Console.WriteLine(string.Join(", ", error.DeliveredChannels));
}
```

Illustrative: the catch body is application-specific; the docs tests assert the exception data and partial-delivery messages.

## Testing

`NotificationFake` implements `INotificationSender` without delivering anything. For channel behavior, register a delegate or class channel with the real sender; the docs tests cover both.

## Limits and errors

- There is no configuration section: callers choose channel names on each `SendAsync`.
- `channels` must contain at least one nonblank, unique name. An empty list throws `ArgumentException`: `At least one channel name is required.`
- A channel name without a matching registration throws `InvalidOperationException`; for `sms` with only `log` and `boom` registered, the message is `No notification channel 'sms' is registered for InvoiceReady. Registered: log, boom.`
- A channel failure throws `NotificationDeliveryException`: `Notification channel 'boom' failed; no channel had delivered yet.` If `log` already delivered, the message is `Notification channel 'boom' failed after delivering to: log.` The original error is `InnerException`; cancellation is not wrapped.
- All requested names are resolved before the first channel runs, so a typo cannot cause partial delivery. Channel names are unique per notification type and compared without case sensitivity.
- The cancellation token is passed to each channel. `OperationCanceledException` reaches the caller unchanged and is not reported as a delivery failure.
- If cancellation is already requested, no channel is invoked.
- Class channels are resolved from DI per scope and can take scoped dependencies; delegate channels are registered directly for their notification type.

## Related packages

- [`Naravel.Notifications.Mail`](https://www.nuget.org/packages/Naravel.Notifications.Mail) adds a mail channel.
- [`Naravel.Notifications.Queue`](https://www.nuget.org/packages/Naravel.Notifications.Queue) adds queued delivery.
- [`Naravel.Mail`](https://www.nuget.org/packages/Naravel.Mail) and [`Naravel.Queue`](https://www.nuget.org/packages/Naravel.Queue) are optional channel dependencies.

See the [Notifications guide](https://github.com/km-arc/Naravel/blob/main/docs/en/notifications.md) and [package source](https://github.com/km-arc/Naravel/tree/main/src/Naravel.Notifications).

Part of [Naravel](https://github.com/km-arc/Naravel). All Naravel packages share one version.
