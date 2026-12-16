# Naravel.Foundation

[![NuGet](https://img.shields.io/nuget/v/Naravel.Foundation)](https://www.nuget.org/packages/Naravel.Foundation)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)

Shared manager infrastructure for Naravel modules that resolve named drivers from configuration.

## Install

| Package | Needs | Providers |
|---|---|---|
| `Naravel.Foundation` | .NET 10; `Microsoft.Extensions.*` abstractions | None; module authors register their own drivers |

Most application projects receive Foundation through a module dependency. Install it directly when building a driver-based module.

## Quick start

`Program.cs`:

```csharp
using Microsoft.Extensions.Options;
using Naravel.Foundation;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelManager<GreeterManager, IGreeter, GreeterOptions>(
    builder.Configuration.GetSection("Greeter"));
builder.Services.AddNaravelDriver<IGreeter>("polite", _ => new PoliteGreeter());
var app = builder.Build();
app.MapGet("/hello", (GreeterManager manager) => manager.Driver("polite").Greet("Ada"));
app.Run();

public interface IGreeter { string Greet(string name); }
public sealed class GreeterOptions : ManagerOptions { }
public sealed class GreeterManager(IServiceProvider sp, IDriverRegistry<IGreeter> registry,
    IOptionsMonitor<GreeterOptions> options) : Manager<IGreeter, GreeterOptions>(sp, registry, options) { }
public sealed class PoliteGreeter : IGreeter
{
    public string Greet(string name) => $"Hello, {name}!";
}
```

`appsettings.json`:

```json
{ "Greeter": { "Default": "polite" } }
```

`GET /hello` returns `Hello, Ada!`. The registrations and driver call are exercised by `The_quickstart_answers_hello_with_the_driver_it_names` in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Foundation.Tests/DocsExampleTests.cs).
The HTTP hosting wrapper is illustrative; the test runs the same registration and manager call without starting Kestrel.

## Tasks

### How do I give a driver its own settings?

```json
{ "Greeter": { "Default": "friendly", "Stores": { "friendly": { "Greeting": "Hi" } } } }
```

```csharp
builder.Services.AddNaravelDriver<IGreeter>("friendly", sp =>
{
    var options = sp.GetRequiredService<IOptionsMonitor<GreeterOptions>>().CurrentValue;
    return new FriendlyGreeter(options.GetStore("friendly")["Greeting"] ?? "Hello");
});
```

This configuration pattern is tested by `A_driver_reads_its_settings_from_its_store`.

### How do I add a driver after the manager is built?

```csharp
manager.Extend("remote", async (sp, ct) =>
{
    var driver = new RemoteGreeter();
    await driver.ConnectAsync(ct);
    return driver;
});
var greeter = await manager.DriverAsync("remote", cancellationToken);
```

Use `DriverAsync` for an asynchronous factory. `Extend_adds_a_synchronous_and_an_asynchronous_driver_to_a_manager_that_is_already_built` runs this pattern.

### How do I test a module with a fake driver?

```csharp
manager.Extend("fake", _ => new FakeGreeter());
Assert.Equal("Hello, Ada!", manager.Driver("fake").Greet("Ada"));
```

This is the example in `A_fake_registered_under_a_name_is_resolved_like_any_other_driver`.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `Default` | Empty; no default is selected | A name registered for this manager |
| `Stores` | Empty, case-insensitive dictionary | Named sections for configured stores |

`GetStore(name)` reads the matching `Stores:<name>` section. Changes to that dictionary invalidate cached drivers; unrelated section changes do not.

## Testing

Register a fake with `Extend` and resolve it through the same manager path as a real driver. The quick example above is run in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Foundation.Tests/DocsExampleTests.cs); no backend is needed.

## Limits and errors

| Condition | Exception |
|---|---|
| Blank driver name | `ArgumentException`: `Driver name must not be blank.` |
| No default and `Driver()` has no name | `InvalidOperationException`: `No default driver is configured for IGreeter. Set the 'Default' option or pass a driver name explicitly.` |
| Requested driver is not registered | `DriverNotRegisteredException`: `Driver 'x' is not registered for IGreeter. Available drivers: polite, shout.` |
| Named store section is missing | `InvalidOperationException`: `Store 'friendly' is not configured. Configured stores: (none).` |

The default and missing-store messages are asserted by [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Foundation.Tests/DocsExampleTests.cs); validation is implemented in [Manager.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Foundation/Manager.cs) and [ManagerOptions.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Foundation/ManagerOptions.cs).

## Related packages

- [Naravel modules and provider packages](https://github.com/km-arc/Naravel/blob/main/docs/en/getting-started.md)
- [Foundation guide](https://github.com/km-arc/Naravel/blob/main/docs/en/foundation.md)
