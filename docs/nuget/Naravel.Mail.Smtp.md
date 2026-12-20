# Naravel.Mail.Smtp

[![NuGet](https://img.shields.io/nuget/v/Naravel.Mail.Smtp.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Mail.Smtp)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Mail.Smtp.svg)](https://www.nuget.org/packages/Naravel.Mail.Smtp)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

Optional SMTP transport for Naravel.Mail, implemented with MailKit.

| Package | Needs | Providers |
|---|---|---|
| `dotnet add package Naravel.Mail.Smtp` | `Naravel.Mail`; the package supplies its MailKit dependency | `smtp` |

## Quick start

`appsettings.json`:

```json
{
  "Mail": {
    "Default": "relay", "From": "app@example.com",
    "Mailers": { "relay": { "Driver": "smtp", "Host": "smtp.example.com", "Port": 587, "Security": "StartTls", "Username": "app", "Timeout": 30 } }
  }
}
```

`Program.cs`:

```csharp
using Naravel.Mail;
using Naravel.Mail.Smtp;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelMail(builder.Configuration);
builder.Services.AddNaravelMailSmtp(builder.Configuration);
var app = builder.Build();
app.MapPost("/welcome", async (IMailer mailer, CancellationToken ct) =>
{
    await mailer.To("ada@example.com").SendAsync(new WelcomeMail(), ct);
    return Results.Accepted();
});
app.Run();
public sealed class WelcomeMail : Mailable
{
    public override MailMessage Build(MailBuilder mail) =>
        mail.Subject("Welcome").Text("Hello").Build();
}
```

Illustrative: sending requires a reachable SMTP server. The page-backed test binds this exact JSON, builds the provider and resolves the SMTP driver without connecting.

## Tasks

### How do I use implicit TLS?

Set `Security` to `SslOnConnect` (typically port 465); the default is `StartTls` (typically port 587):

```csharp
var options = new SmtpMailOptions { Security = SmtpSecurity.SslOnConnect, Port = 465 };
```

The docs test checks the mapping for `StartTls`, `SslOnConnect` and `None`.

### What happens when the server rejects a recipient?

The MailKit exception reaches the caller unchanged. Handle the specific exception if the application needs a recipient-rejection path:

```csharp
using MailKit.Net.Smtp;

try
{
    await mailer.To("ada@example.com").SendAsync(new WelcomeMail(), ct);
}
catch (SmtpCommandException)
{
    // Handle the server rejection.
}
```

Illustrative: the catch body is application-specific; the docs test verifies a rejected recipient reaches the caller as `SmtpCommandException` using the in-process fake SMTP server.

### How do I supply the password?

Keep it out of committed JSON and set the environment variable `Mail__Mailers__relay__Password`.

Illustrative: the environment variable is supplied by the deployment, so the docs tests intentionally do not set a credential.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `Mail:Default` | `log` | A configured mailer name |
| `Mail:From` | `null` | A valid sender address when required by the message |
| `Mail:Mailers:<name>:Driver` | Not configured | `smtp` |
| `Mail:Mailers:<name>:Host` | Empty; required | SMTP host name |
| `Mail:Mailers:<name>:Port` | `587` | Integer from `1` to `65535` |
| `Mail:Mailers:<name>:Security` | `StartTls` | `StartTls`, `SslOnConnect`, `None` |
| `Mail:Mailers:<name>:Username`, `Password` | `null` | Optional credentials; authentication runs only when `Username` is set |
| `Mail:Mailers:<name>:Timeout` | `30` seconds | Positive number of seconds |

## Testing

The configuration test resolves the registered `SmtpMailTransport` without opening a connection. The send test uses the package's in-process fake SMTP server; no external mail service is required.

## Limits and errors

- A missing host throws `InvalidOperationException`: `The smtp mail transport needs a Host (Mail:Mailers:<name>:Host).`
- Invalid `Security` fails when the transport is first created with `Mail:Mailers:relay:Security 'tls13' must be StartTls, SslOnConnect or None.`
- Each send opens and closes its own connection. A network or server failure reaches the caller unchanged; the transport does not retry. Queued mail retries follow the Queue job's retry policy and may deliver twice after an ambiguous failure.
- `None` sends credentials and message data without encryption; use it only with a local test server.

## Related packages

- [`Naravel.Mail`](https://www.nuget.org/packages/Naravel.Mail) provides `IMailer`, mailables and the `array` transport.
- [`Naravel.Mail.Queue`](https://www.nuget.org/packages/Naravel.Mail.Queue) queues a message for a worker.

See the [Mail guide](https://github.com/km-arc/Naravel/blob/main/docs/en/mail.md) and [provider source](https://github.com/km-arc/Naravel/tree/main/src/Naravel.Mail.Smtp).

Part of [Naravel](https://github.com/km-arc/Naravel). All Naravel packages share one version.
