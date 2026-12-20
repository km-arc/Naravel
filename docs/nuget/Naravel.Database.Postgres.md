# Naravel.Database.Postgres

[![NuGet](https://img.shields.io/nuget/v/Naravel.Database.Postgres.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Database.Postgres)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Database.Postgres.svg)](https://www.nuget.org/packages/Naravel.Database.Postgres)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

PostgreSQL driver for Naravel.Database, built on Npgsql.

| Package | Needs | Providers |
|---|---|---|
| `Naravel.Database.Postgres` | `Naravel.Database` (installed transitively) | PostgreSQL through Npgsql; driver value `pgsql` |

```sh
dotnet add package Naravel.Database.Postgres
```

## Quick start

This registration-only example does not contact the server. It prints the configured connection name and dialect; a query opens the connection.
The ASP.NET host wrapper is illustrative; `DocsExampleTests` binds this JSON to the real registration and checks the displayed connection name and dialect without starting a listener.

`appsettings.json`:

```json
{ "Database": { "Default": "main", "Connections": {
  "main": { "Driver": "pgsql", "ConnectionString": "Host=localhost;Port=5432;Database=app;Username=app" }
} } }
```

`Program.cs`:

```csharp
using Naravel.Database;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelDatabase(builder.Configuration);
builder.Services.AddNaravelPostgresDatabase(builder.Configuration);
var app = builder.Build();
var connection = app.Services.GetRequiredService<DatabaseManager>().Connection("main");
Console.WriteLine($"{connection.Name}: {connection.Dialect}");
await app.RunAsync();
```

Expected startup output: `main: Postgres`. Keep passwords out of committed configuration; use a secret provider or `Database__Connections__main__ConnectionString`.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `Database:Default` | No built-in default | Name of a configured connection |
| `Database:Connections:<name>:Driver` | None | `pgsql` (not `postgres`) |
| `Database:Connections:<name>:ConnectionString` | None | Npgsql connection string; required |

## Testing

Use the base package's `DatabaseFake` for code that accepts `IDatabase`; it records calls without connecting:

```csharp
using FluentAssertions;
using Naravel.Database.Testing;

// LeaderboardService is application code that accepts IDatabase.
var fake = new DatabaseFake().ReturnRows(
    [new Dictionary<string, object?> { ["id"] = 1 }],
    sqlContains: "from \"users\"");
var rows = await new LeaderboardService(fake).TopAsync(10);
rows.Should().ContainSingle();
fake.AssertExecuted(q => q.Sql.Contains("\"votes\" >=") && (int)q.Bindings[0]! == 10);
```

`DocsExampleTests` verifies this fake example. The provider registration quick start is also tested without opening a PostgreSQL connection.

## Limits and errors

Resolving a configured PostgreSQL connection without `ConnectionString` throws `InvalidOperationException`: `The pgsql database connection 'main' needs 'ConnectionString' in its configuration section.`

See the [database dialect contract](https://github.com/km-arc/Naravel/blob/main/docs/en/database-dialects.md) for engine-specific query behavior.

## Related packages

- [`Naravel.Database`](https://github.com/km-arc/Naravel/blob/main/docs/nuget/Naravel.Database.md) — query builder and named connections.
- [`Naravel.Database.EntityFrameworkCore`](https://github.com/km-arc/Naravel/blob/main/docs/nuget/Naravel.Database.EntityFrameworkCore.md) — EF Core connection and transaction interop.
