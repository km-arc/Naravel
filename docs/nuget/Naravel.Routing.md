# Naravel.Routing

[![NuGet](https://img.shields.io/nuget/v/Naravel.Routing)](https://www.nuget.org/packages/Naravel.Routing)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)

ASP.NET Core routing extensions for fluent groups, named URLs, model binding, and route middleware.

## Install

| Package | Needs | Providers |
|---|---|---|
| `Naravel.Routing` | .NET 10 and `Microsoft.AspNetCore.App` | Optional `Naravel.Routing.Cache` for shared throttling |

## Quick start

`Program.cs`:

```csharp
using Naravel.Routing;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelRouting(o =>
    o.ConfigureThrottlePolicy("api", 60, TimeSpan.FromMinutes(1)));
var app = builder.Build();
app.UseNaravelRouting();
app.MapNaravel(r =>
{
    r.Get("/", () => "home").Name("home");
    r.Prefix("api").Name("api.").Middleware("throttle:api").Group(api =>
        api.Get("users/{id}", (int id) => $"user {id}")
            .Where("id", "[0-9]+").Name("users.show"));
    r.Get("/links", (IUrlGenerator urls) =>
        urls.Route("api.users.show", new { id = 7 }));
});
app.Run();
```

There is no JSON configuration section; routing is configured in code at startup. `GET /api/users/7` returns `user 7`, `/api/users/abc` is a 404, and `/links` returns `/api/users/7`. These routes are exercised by `The_quickstart_routes_answer_as_the_guide_says` in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Routing.Tests/DocsExampleTests.cs).
The `WebApplication` host is illustrative; the test runs the route mappings through ASP.NET Core `TestServer`.

## Tasks

### How do I constrain a route and build its named URL?

```csharp
r.Get("users/{id}", (int id) => $"user {id}")
    .Where("id", "[0-9]+").Name("users.show");
var url = urls.Route("users.show", new { id = 7 });
```

The quickstart test checks both the constraint and generated URL.

### How do I test custom route middleware?

```csharp
var context = new DefaultHttpContext();
var reached = false;
await new RequireRole().InvokeAsync(
    context, _ => { reached = true; return Task.CompletedTask; },
    new MiddlewareArguments(new[] { "admin" }));
```

`RequireRole` is app-defined. `Role_middleware_takes_its_argument_and_short_circuits` verifies this direct middleware test; route middleware in a host requires `UseNaravelRouting()`.

### How do I throttle a route?

```csharp
builder.Services.AddNaravelRouting(o =>
    o.ConfigureThrottlePolicy("login", 5, TimeSpan.FromMinutes(1)));
```

`Throttle_policy_admits_five_then_answers_429_with_Retry_After` checks the configured policy and response headers.

### How do I map resource endpoints?

```csharp
r.ApiResource("authors", new ResourceHandlers
{
    Index = () => Results.Ok(new[] { "Ada", "Alan" }),
    Show = (string author) => Results.Ok(author),
    Destroy = (string author) => Results.NoContent()
});
```

`Group_binding_resource_and_named_urls_work_as_the_guide_says` exercises these resource handlers.

## Route behavior

- Groups can add prefixes, route-name prefixes, domains, and middleware to child routes.
- Route constraints and model bindings run through ASP.NET Core's routing pipeline; handlers remain ordinary Minimal API delegates.
- Named routes can be generated with `IUrlGenerator.Route(name, values)`; missing values or unknown route names are errors.
- `Get` also matches `HEAD`, and the route mapper supports `Post`, `Match`, `Any`, redirects, and fallback handlers.
- Middleware aliases, groups, and priority are configured once in `AddNaravelRouting`. There is no JSON binding or hot reload.
- Built-in aliases include `bindings`, `throttle`, `signed`, `maintenance`, `cache.headers`, `trim`, `convert.empty`, and `guest`.
- The package uses ASP.NET Core endpoints and middleware rather than replacing the native routing system.

## Configuration

Routing has no JSON keys or hot reload. Configure it through `AddNaravelRouting`:

| Key | Default | Valid values |
|---|---|---|
| `Throttle.StoreTimeout` | 250 ms | Positive duration |
| `Throttle.BreakerPeriod` | 5 seconds | Positive duration |
| `ThrottleFailureMode` | `DegradeToLocal` | `DegradeToLocal`, `FailClosed`, or `FailOpen` |
| Throttle policy | None | Nonblank name, positive permit limit, positive window |

## Testing

The route tests use ASP.NET Core `TestServer`; middleware can also be tested with a `DefaultHttpContext` and a delegate for `next`. See the tested examples in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Routing.Tests/DocsExampleTests.cs).

## Limits and errors

- The built-in throttle is process-local and fixed-window; a short window boundary can admit up to twice the configured limit. Use `Naravel.Routing.Cache` with a supported shared Cache store when instances must share a quota. Memcached counters are unsupported.
- `UseNaravelRouting()` is required for Naravel route middleware; without it, `.Middleware(...)` does not run.
- An invalid `throttle` middleware argument throws `InvalidOperationException`: `Throttle middleware expects a configured policy name or positive permit-limit and window-minute arguments.`

The configuration and throttle defaults are defined in [RoutingOptions.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Routing/Options/RoutingOptions.cs) and [ThrottleOptions.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Routing/Options/ThrottleOptions.cs). The Memcached limitation is documented in the [Cache guide](https://github.com/km-arc/Naravel/blob/main/docs/en/cache.md#provider-behavior-and-limitations).

## Related packages

- [Naravel.Routing.Cache](https://github.com/km-arc/Naravel/blob/main/docs/nuget/Naravel.Routing.Cache.md)
- [Routing guide](https://github.com/km-arc/Naravel/blob/main/docs/en/routing.md)
