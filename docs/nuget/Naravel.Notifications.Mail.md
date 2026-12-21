# Naravel.Notifications.Mail

[![NuGet](https://img.shields.io/nuget/v/Naravel.Notifications.Mail.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Notifications.Mail)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Notifications.Mail.svg)](https://www.nuget.org/packages/Naravel.Notifications.Mail)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

Mail channel for typed Naravel notifications, backed by Naravel.Mail.

| Package | Needs | Providers |
|---|---|---|
| `dotnet add package Naravel.Notifications.Mail` | `Naravel.Notifications` and `Naravel.Mail` | Channel name `mail`; `Naravel.Mail` transports |

## Quick start

`appsettings.json`:

```json
{
  "Mail": {
    "Default": "array",
    "From": "app@example.com",
    "Mailers": { "array": { "Driver": "array" } }
  }
}
```

`Program.cs`:

```csharp
using Naravel.Mail;
using Naravel.Notifications;
using Naravel.Notifications.Mail;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelNotifications();
builder.Services.AddNaravelMail(builder.Configuration);
builder.Services.AddMailNotificationChannel<InvoiceReady>(
    address: c => c.GetRecipient<User>().Email,
    mailable: n => new InvoiceMail(n));
var app = builder.Build();

app.MapPost("/invoice/{id:int}", async (
    int id,
    INotificationSender notifications,
    CancellationToken ct) =>
{
    await notifications.SendAsync(new User("ada@example.com"), new InvoiceReady(id), ["mail"], ct);
    return Results.Accepted();
});
app.Run();
```

The page-backed test sends through the `array` transport and asserts the recipient and sender. Production uses the configured SMTP, log or another registered mail transport.

## Tasks

### How do I use another mailer or channel name?

Pass `mailer` and `name` to the registration:

```csharp
services.AddMailNotificationChannel<InvoiceReady>(
    c => c.GetRecipient<User>().Email,
    n => new InvoiceMail(n),
    mailer: "relay",
    name: "billing-mail");
```

This is covered by the package's mail-channel tests.

### How do I compose mail with another channel?

Name channels in delivery order:

```csharp
await notifications.SendAsync(recipient, new InvoiceReady(7), ["audit", "mail"], ct);
```

The notification package resolves all names before the first channel runs.

### How do I test a mail notification?

Use the `array` transport, or inject `NotificationFake` when testing the sender itself:

```csharp
var transport = (ArrayMailTransport)await mailManager.DriverAsync("array");
transport.Sent.Should().ContainSingle();
```

The package test records the sent message without a network service.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `Mail:Default` | `log` | A configured mailer name |
| `Mail:From` | `null` | A sender address |
| `Mail:Mailers:<name>:Driver` | Not configured | `array` or another registered mail transport |

## Testing

The `array` transport records `Mailable` output. `NotificationFake` records requested channel names and runs no channel.

## Limits and errors

- The channel name is `mail` unless `name:` is supplied.
- The mail channel wraps channel failures in `NotificationDeliveryException`; the original transport or address error is `InnerException`.
- A null `mailable` result throws `InvalidOperationException`: `The mailable factory for InvoiceReady returned null.` at [MailNotificationChannel.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Notifications.Mail/MailNotificationChannel.cs):18-19.
- The channel uses Naravel.Mail address validation and the selected mailer's From and transport rules.

## Related packages

- [`Naravel.Notifications`](https://www.nuget.org/packages/Naravel.Notifications) provides typed delivery and `NotificationFake`.
- [`Naravel.Mail`](https://www.nuget.org/packages/Naravel.Mail) provides mailables and transports.

See the [Notifications guide](https://github.com/km-arc/Naravel/blob/main/docs/en/notifications.md) and [package source](https://github.com/km-arc/Naravel/tree/main/src/Naravel.Notifications.Mail).
