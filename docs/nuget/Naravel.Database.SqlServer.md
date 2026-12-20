# Naravel.Database.SqlServer

[![NuGet](https://img.shields.io/nuget/v/Naravel.Database.SqlServer.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Database.SqlServer)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Database.SqlServer.svg)](https://www.nuget.org/packages/Naravel.Database.SqlServer)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

SQL Server driver for Naravel.Database, built on Microsoft.Data.SqlClient.

| Package | Needs | Providers |
|---|---|---|
| `Naravel.Database.SqlServer` | `Naravel.Database` (installed transitively) | SQL Server through Microsoft.Data.SqlClient; driver value `sqlserver` |

```sh
dotnet add package Naravel.Database.SqlServer
```

## Quick start

This registration-only example does not contact the server. It prints the configured connection name and dialect; a query opens the connection.
The ASP.NET host wrapper is illustrative; `DocsExampleTests` binds this JSON to the real registration and checks the displayed connection name and dialect without starting a listener.

`appsettings.json`:

```json
{ "Database": { "Default": "main", "Connections": {
  "main": { "Driver": "sqlserver", "ConnectionString": "Server=localhost,1433;Database=app;User Id=app" }
} } }
```

`Program.cs`:

```csharp
using Naravel.Database;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelDatabase(builder.Configuration);
builder.Services.AddNaravelSqlServerDatabase(builder.Configuration);
var app = builder.Build();
var connection = app.Services.GetRequiredService<DatabaseManager>().Connection("main");
Console.WriteLine($"{connection.Name}: {connection.Dialect}");
await app.RunAsync();
```

Expected startup output: `main: SqlServer`. Keep passwords out of committed configuration; use a secret provider or `Database__Connections__main__ConnectionString`.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `Database:Default` | No built-in default | Name of a configured connection |
| `Database:Connections:<name>:Driver` | None | `sqlserver` |
| `Database:Connections:<name>:ConnectionString` | None | Microsoft.Data.SqlClient connection string; required |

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

`DocsExampleTests` verifies this fake example. The provider registration quick start is tested without opening a SQL Server connection.

## Limits and errors

Resolving a configured SQL Server connection without `ConnectionString` throws `InvalidOperationException`: `The sqlserver database connection 'main' needs 'ConnectionString' in its configuration section.`

`TrustServerCertificate=true` is for local or test servers with a self-signed certificate, not production. See the [database dialect contract](https://github.com/km-arc/Naravel/blob/main/docs/en/database-dialects.md) for engine-specific query behavior.

## Related packages

- [`Naravel.Database`](https://github.com/km-arc/Naravel/blob/main/docs/nuget/Naravel.Database.md) — query builder and named connections.
- [`Naravel.Database.EntityFrameworkCore`](https://github.com/km-arc/Naravel/blob/main/docs/nuget/Naravel.Database.EntityFrameworkCore.md) — EF Core connection and transaction interop.
