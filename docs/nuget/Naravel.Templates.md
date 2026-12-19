# Naravel.Templates

[![NuGet](https://img.shields.io/nuget/v/Naravel.Templates)](https://www.nuget.org/packages/Naravel.Templates)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)

A `dotnet new` template pack for a Naravel application and common application classes.

## Install

| Package | Needs | Providers |
|---|---|---|
| `Naravel.Templates` | .NET 10 SDK and `dotnet new` | Generated app choices add the selected Naravel database, cache, queue, and mail packages |

## Quick start

The package is content-only and has no matching `DocsExampleTests.cs`; all command and generated-file snippets on this page are illustrative for that reason. The template source and its generated app tests are linked below.

```sh
dotnet new install Naravel.Templates
dotnet new naravel -n SmokeApp
cd SmokeApp
dotnet run
```

The generated app listens at the address printed by `dotnet run`; `/` serves the welcome page and `/up` is the health check. Default settings use SQLite, Memory cache, the File queue, and log mail.

The generated `Program.cs` loads files from `config/` with a template-local helper before these module registrations; this excerpt shows the registrations:

```csharp
builder.Services.AddNaravelCache(builder.Configuration);
builder.Services.AddNaravelMail(builder.Configuration);
builder.Services.AddQueue(builder.Configuration).AddFileDriver(builder.Configuration);
builder.Services.AddQueueWorker();
builder.Services.AddNaravelEvents();
builder.Services.AddNaravelRouting();
```

For example, the generated `config/cache.json` selects Memory by default:

```json
{
  "Cache": {
    "Default": "memory",
    "AppPrefix": "SmokeApp",
    "Stores": { "memory": { "Driver": "memory" } }
  }
}
```

The generated application tests its registration flow with `EventFake`, `QueueFake`, and `MailFake`; they need no queue or mail server.

## Generated layout

| Path | Purpose |
|---|---|
| `app/` | Controllers, events, listeners, jobs, and mailables |
| `bootstrap/` | Configuration loading |
| `config/` | One JSON file per configured module |
| `routes/` | Route registration |
| `resources/` | Files served by the application |
| `tests/` | The generated application test project, unless `--no-tests` is selected |

## Tasks

### How do I choose different drivers when generating an app?

```sh
dotnet new naravel -n SmokeApp --database postgres --cache redis --queue redis --mail smtp
```

This selects the matching provider packages and config placeholders; the chosen services must be available before running the app.

### How do I omit the database or generated tests?

```sh
dotnet new naravel -n NoDatabaseApp --database none
dotnet new naravel -n NoTestsApp --no-tests
```

`--database none` omits the database packages, registration, and `config/database.json`; `--no-tests` omits `tests/`. The options are separate so each generated-app choice can be verified independently.

### How do I add a job class to the generated app?

```sh
dotnet new naravel-job -n SendWelcome -o app/Jobs
```

Item templates also include `naravel-event`, `naravel-listener`, `naravel-mailable`, and `naravel-controller`.

## Configuration

| Option | Default | Valid values |
|---|---|---|
| `--database` | `sqlite` | `sqlite`, `postgres`, `mysql`, `sqlserver`, `none` |
| `--cache` | `memory` | `memory`, `redis` |
| `--queue` | `file` | `file`, `memory`, `redis`, `rabbitmq`, `kafka` |
| `--mail` | `log` | `log`, `smtp` |
| `--no-tests` | `false` | Boolean flag |

The choice names and defaults come from [template.json](https://github.com/km-arc/Naravel/blob/main/templates/Naravel.Templates/content/naravel/.template.config/template.json).

## Testing

The generated project includes `tests/<AppName>.Tests`; run it from the generated app root with `dotnet test tests/<AppName>.Tests/<AppName>.Tests.csproj`. Its registration-flow examples are in [RegistrationFlowTests.cs](https://github.com/km-arc/Naravel/blob/main/templates/Naravel.Templates/content/naravel/tests/NaravelApp.Tests/RegistrationFlowTests.cs).

## Limits and errors

- The pack contains templates, not a compiled Naravel runtime assembly. Generated projects target `net10.0`.
- Selecting a server-backed provider adds configuration placeholders, not the service itself. Set credentials and service addresses through environment variables or user secrets.
- `--no-tests` deliberately omits the generated test project.

## Related packages

- [Getting started](https://github.com/km-arc/Naravel/blob/main/docs/en/getting-started.md)
- [Template source and configuration](https://github.com/km-arc/Naravel/blob/main/templates/Naravel.Templates/content/naravel/Program.cs)
