# Naravel.Mail.Queue

[![NuGet](https://img.shields.io/nuget/v/Naravel.Mail.Queue.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Mail.Queue)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Mail.Queue.svg)](https://www.nuget.org/packages/Naravel.Mail.Queue)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

Optional Naravel.Mail adapter that queues built message data for a Naravel.Queue worker.

| Package | Needs | Providers |
|---|---|---|
| `dotnet add package Naravel.Mail.Queue` | `Naravel.Mail`, `Naravel.Queue`, and a queue driver | Any registered `Naravel.Queue` driver; the sample uses Memory |

## Quick start

`appsettings.json`:

```json
{
  "NaravelQueue": {
    "Default": "mail", "Stores": { "mail": { "Driver": "memory" } }
  },
  "Mail": {
    "Default": "array", "From": "app@example.com",
    "Mailers": { "array": { "Driver": "array" } }
  }
}
```

`Program.cs`:

```csharp
using Naravel.Mail;
using Naravel.Queue.Extensions;
using Naravel.Queue.Memory;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddQueue(builder.Configuration).AddMemoryDriver(builder.Configuration);
builder.Services.AddNaravelMail(builder.Configuration);
builder.Services.AddNaravelMailQueue();
builder.Services.AddQueueWorker();
var app = builder.Build();
app.MapPost("/welcome", async (string email, IMailer mailer, CancellationToken ct) =>
{
    await mailer.To(email).QueueAsync(new WelcomeMail(), ct);
    return Results.Accepted();
});
app.Run();
public sealed class WelcomeMail : Mailable
{
    public override MailMessage Build(MailBuilder mail) =>
        mail.Subject("Welcome").Text("Hello from the queue").Build();
}
```

The endpoint returns `202 Accepted`; the in-process worker sends the message through the `array` transport. The page-backed test verifies the exact JSON settings and the resulting message.

## Tasks

### How do I choose the mail transport?

Select the transport when building the pending mail; the worker uses that same registered name:

```csharp
await mailManager.Mailer("smtp").To(email).QueueAsync(new WelcomeMail(), ct);
```

Illustrative: `smtp` must be registered by `Naravel.Mail.Smtp`, and the worker needs a reachable SMTP server.

### How do I choose the queue connection and queue?

These are code options, not JSON keys:

```csharp
services.AddNaravelMailQueue(options =>
{
    options.Connection = "mail";
    options.Queue = "outbound";
});
```

The docs test checks these values through the registered `MailQueueOptions`.

### What happens if I queue mail without this adapter?

`QueueAsync` fails with an installation message. Register `AddNaravelMailQueue()` to enable it; use `SendAsync` for immediate delivery.

## Configuration

| Option | Default | Valid values |
|---|---|---|
| `MailQueueOptions.Connection` | `null` (the Queue default connection) | A registered queue connection name |
| `MailQueueOptions.Queue` | `null` (the Queue `default` queue) | A queue name consumed by a worker |

## Testing

The quick start uses the `array` mail transport and the in-memory queue driver. `ArrayMailTransport` records the delivered message without contacting an SMTP server.

## Limits and errors

- Queue delivery is at least once; a worker that stops after the transport accepts a message but before acknowledgment can send it again. Queue retry and backoff rules apply.
- Only sender, recipients, subject, text/HTML bodies and the selected transport are stored. The `Mailable` type is not serialized; attachments are not included.
- Without the adapter, `QueueAsync` throws `InvalidOperationException`: `No mail queue adapter is registered. Install Naravel.Mail.Queue and call services.AddNaravelMailQueue(), or use SendAsync.`

## Related packages

- [`Naravel.Mail`](https://www.nuget.org/packages/Naravel.Mail) provides mailables, transports and `IMailer`.
- [`Naravel.Mail.Smtp`](https://www.nuget.org/packages/Naravel.Mail.Smtp) adds SMTP delivery.
- [`Naravel.Queue`](https://www.nuget.org/packages/Naravel.Queue) provides jobs and workers.

See the [Mail guide](https://github.com/km-arc/Naravel/blob/main/docs/en/mail.md), [Queue guide](https://github.com/km-arc/Naravel/blob/main/docs/en/queue.md), and [adapter source](https://github.com/km-arc/Naravel/tree/main/src/Naravel.Mail.Queue).

Part of [Naravel](https://github.com/km-arc/Naravel). All Naravel packages share one version.
