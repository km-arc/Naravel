# Naravel.Database.Sqlite

[![NuGet](https://img.shields.io/nuget/v/Naravel.Database.Sqlite.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Database.Sqlite)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Database.Sqlite.svg)](https://www.nuget.org/packages/Naravel.Database.Sqlite)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

SQLite driver for Naravel.Database, built on Microsoft.Data.Sqlite.

| Package | Needs | Providers |
|---|---|---|
| `Naravel.Database.Sqlite` | `Naravel.Database` (installed transitively) | SQLite through Microsoft.Data.Sqlite; driver value `sqlite` |

```sh
dotnet add package Naravel.Database.Sqlite
```

## Quick start

This example registers a file-backed SQLite connection and prints its name and dialect. No file is created until a database operation opens it.
The ASP.NET host wrapper is illustrative; `DocsExampleTests` binds this JSON to the real registration and checks the displayed connection name and dialect without starting a listener.

`appsettings.json`:

```json
{ "Database": { "Default": "main", "Connections": {
  "main": { "Driver": "sqlite", "Path": "app.db" }
} } }
```

`Program.cs`:

```csharp
using Naravel.Database;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelDatabase(builder.Configuration);
builder.Services.AddNaravelSqliteDatabase(builder.Configuration);
var app = builder.Build();
var connection = app.Services.GetRequiredService<DatabaseManager>().Connection("main");
Console.WriteLine($"{connection.Name}: {connection.Dialect}");
await app.RunAsync();
```

Expected startup output: `main: Sqlite`. For an in-memory database, set `Path` to `:memory:`; its data lives until the driver is disposed.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `Database:Default` | No built-in default | Name of a configured connection |
| `Database:Connections:<name>:Driver` | None | `sqlite` |
| `Database:Connections:<name>:Path` | None | A file path or `:memory:`; use this or `ConnectionString` |
| `Database:Connections:<name>:ConnectionString` | None | Microsoft.Data.Sqlite connection string; use this or `Path` |

## Testing

The `DatabaseFake` from the base package tests application code without a server or file:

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

`DocsExampleTests` verifies the fake. Its SQLite quick-start configuration is resolved through the real registration and manager.

## Limits and errors

Resolving a configured SQLite connection with neither `ConnectionString` nor `Path` throws `InvalidOperationException`: `The sqlite database connection 'main' needs either 'ConnectionString' or 'Path' in its configuration section.`

In-memory connections are given a shared-cache database that remains available while the driver is alive. SQLite refuses `LockForUpdate`, `SharedLock`, and `WhereFullText`; see the [database dialect contract](https://github.com/km-arc/Naravel/blob/main/docs/en/database-dialects.md).

## Related packages

- [`Naravel.Database`](https://github.com/km-arc/Naravel/blob/main/docs/nuget/Naravel.Database.md) — query builder and named connections.
- [`Naravel.Database.EntityFrameworkCore`](https://github.com/km-arc/Naravel/blob/main/docs/nuget/Naravel.Database.EntityFrameworkCore.md) — EF Core connection and transaction interop.
