# Naravel.Mail

[![NuGet](https://img.shields.io/nuget/v/Naravel.Mail)](https://www.nuget.org/packages/Naravel.Mail)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)

Typed mailables and named transports, with built-in logging and array transports plus a test fake.

## Install

| Package | Needs | Providers |
|---|---|---|
| `Naravel.Mail` | .NET 10; `Naravel.Foundation` | Built-in `log` and `array`; optional `Naravel.Mail.Smtp` and `Naravel.Mail.Queue` |

## Quick start

`appsettings.json`:

```json
{
  "Mail": {
    "Default": "array",
    "From": "app@example.com"
  }
}
```

`Program.cs`:

```csharp
using Naravel.Mail;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelMail(builder.Configuration);
var app = builder.Build();
app.MapPost("/welcome", async (string email, string name, IMailer mailer, CancellationToken ct) =>
{
    await mailer.To(email).SendAsync(new WelcomeMail(name), ct);
    return Results.Accepted();
});
app.Run();

public sealed class WelcomeMail(string name) : Mailable
{
    public override MailMessage Build(MailBuilder mail) =>
        mail.Subject("Welcome").Text($"Hi {name}").Html($"<p>Hi {name}</p>").Build();
}
```

The endpoint returns `202`; the configured array transport captures a message from `app@example.com`. The HTTP wrapper is illustrative because `The_quickstart_mailable_is_delivered_with_the_configured_sender` exercises the registration and send without starting Kestrel.

## Tasks

### How do I add a sender, CC, and BCC for one message?

```csharp
public override MailMessage Build(MailBuilder mail) =>
    mail.From("reports@example.com").Cc("manager@example.com")
        .Bcc("archive@example.com").Subject("Monthly report")
        .Text("Your monthly report is ready.").Build();
```

`A_mailable_can_set_its_own_sender_and_copies` verifies the sender and both copies.

### How do I send a prepared message?

```csharp
public Task SendReceiptAsync(IMailer mailer, CancellationToken ct) =>
    mailer.SendAsync(
        new MailMessage("app@example.com", "user@example.com", "Receipt", "Thanks!"), ct);
```

`MailMessage` validates its addresses and body before a transport is called.

### How do I assert a message was sent?

```csharp
using Naravel.Mail.Testing;

var fake = new MailFake { DefaultFrom = "app@example.com" };
await fake.To("ada@example.com").SendAsync(new WelcomeMail("Ada"));
fake.AssertSent(m => m.To.Contains("ada@example.com") && m.Subject == "Welcome");
fake.AssertSentCount(1);
```

`MailFake_assertions_fail_with_the_messages_in_the_guide` exercises send and assertion behavior.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `Mail:Default` | `log` | Name of a configured transport |
| `Mail:From` | None | Valid sender address |
| `Mail:Mailers:<name>:Driver` | None | `log`, `array`, or a driver from an installed package |

## Testing

Use `Naravel.Mail.Testing.MailFake` as `IMailer`. It records sent and queued messages and supports message predicates, count assertions, and reset without an SMTP server.

## Limits and errors

- The default `log` transport writes a message to the application log and delivers nothing. SMTP requires `Naravel.Mail.Smtp`; `QueueAsync` requires `Naravel.Mail.Queue`.
- A message without a sender throws `InvalidOperationException`: `The mail has no sender. Call From(...) in Mailable.Build or set Mail:From in configuration.`
- A message without a recipient throws `ArgumentException`: `A mail message needs at least one recipient.`
- A message without a text or HTML body throws `ArgumentException`: `A mail message needs a text body, an HTML body, or both.`
- Queueing without the adapter throws `InvalidOperationException`: `No mail queue adapter is registered. Install Naravel.Mail.Queue and call services.AddNaravelMailQueue(), or use SendAsync.`

These errors are checked in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Mail.Tests/DocsExampleTests.cs); messages are raised by [MailBuilder.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Mail/MailBuilder.cs), [MailMessage.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Mail/MailMessage.cs), and [TransportMailer.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Mail/TransportMailer.cs).

## Related packages

- [Naravel.Mail.Smtp](https://github.com/km-arc/Naravel/blob/main/docs/nuget/Naravel.Mail.Smtp.md)
- [Mail guide](https://github.com/km-arc/Naravel/blob/main/docs/en/mail.md)
