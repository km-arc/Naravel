# Naravel.Database.EntityFrameworkCore

[![NuGet](https://img.shields.io/nuget/v/Naravel.Database.EntityFrameworkCore.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Database.EntityFrameworkCore)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Database.EntityFrameworkCore.svg)](https://www.nuget.org/packages/Naravel.Database.EntityFrameworkCore)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

Run Naravel query-builder statements on an EF Core `DbContext` connection and its current transaction.

| Package | Needs | Providers |
|---|---|---|
| `Naravel.Database.EntityFrameworkCore` | `Naravel.Database`, EF Core Relational, and the EF provider used by the app | SQLite, SQL Server, PostgreSQL (Npgsql), MySQL |

```sh
dotnet add package Naravel.Database.EntityFrameworkCore
dotnet add package Microsoft.EntityFrameworkCore.Sqlite
```

## Quick start

This minimal API starts with one account at 500 minor currency units. A successful charge updates the account and inserts a charge row in the same EF-owned transaction.
The ASP.NET host and route wrapper are illustrative; `DocsExampleTests` binds the same connection-string key and runs the database transaction against in-memory SQLite without starting an HTTP listener.

`appsettings.json`:

```json
{ "ConnectionStrings": { "Accounts": "Data Source=accounts.db" } }
```

`Program.cs`:

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Naravel.Database.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddDbContext<AccountsDb>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("Accounts")));
var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AccountsDb>();
    await db.Database.EnsureCreatedAsync();
    if (!await db.Accounts.AnyAsync())
    {
        db.Accounts.Add(new Account { Id = 1, Balance = 500 });
        await db.SaveChangesAsync();
    }
}

app.MapPost("/accounts/{id:int}/charge", async (int id, long amount, AccountsDb db, CancellationToken ct) =>
{
    await using var transaction = await db.Database.BeginTransactionAsync(ct);
    var changed = await db.Query("Accounts")
        .Where("Id", id)
        .Where("Balance", ">=", amount)
        .DecrementAsync("Balance", amount, cancellationToken: ct);
    if (changed == 0) return Results.NotFound();

    var balance = await db.Accounts.Where(account => account.Id == id).Select(account => account.Balance).SingleAsync(ct);
    db.Charges.Add(new Charge { AccountId = id, Amount = amount });
    await db.SaveChangesAsync(ct);
    await transaction.CommitAsync(ct);
    return Results.Ok(new { balance });
});

app.Run();

public sealed class Account { public int Id { get; set; } public long Balance { get; set; } }
public sealed class Charge { public int Id { get; set; } public int AccountId { get; set; } public long Amount { get; set; } }
public sealed class AccountsDb(DbContextOptions<AccountsDb> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Charge> Charges => Set<Charge>();
}
```

`POST /accounts/1/charge?amount=125` returns `{"balance":375}`. The builder update and EF insert commit together; use the table and column names mapped by EF Core.

## How do I query a table through the context?

`DbContext.Query` executes on that context's connection and current transaction:

```csharp
var rows = await db.Query("Accounts").Where("Balance", ">=", 100).GetAsync();
```

The query builder bypasses EF change tracking. Reload tracked entities or query with `AsNoTracking()` after a builder write.

## How do I include builder calls in an EF transaction?

Start and finish the transaction on the context. The builder joins it and does not commit or roll back a transaction it did not start:

```csharp
await using var transaction = await db.Database.BeginTransactionAsync(ct);
var changed = await db.Query("Accounts")
    .Where("Id", id)
    .Where("Balance", ">=", amount)
    .DecrementAsync("Balance", amount);
if (changed == 0) return;
db.Charges.Add(new Charge { AccountId = id, Amount = amount });
await db.SaveChangesAsync(ct);
await transaction.CommitAsync(ct);
```

## How do I send queries through Naravel's listeners?

Register `Naravel.Database` as usual, then borrow the context through `IDatabase.Using`:

```csharp
var borrowed = naravelDatabase.Using(db);
var count = await borrowed.ScalarAsync<long>("select count(*) from Accounts", cancellationToken: ct);
```

## How do I test without a database server?

Keep an in-memory SQLite connection open for the lifetime of the context:

```csharp
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

await using var connection = new SqliteConnection("Data Source=:memory:");
await connection.OpenAsync();
var options = new DbContextOptionsBuilder<AccountsDb>().UseSqlite(connection).Options;
await using var db = new AccountsDb(options);
await db.Database.EnsureCreatedAsync();
```

`DocsExampleTests` runs the connection-string lookup and database operations using this in-memory setup; it does not start the illustrative web host.

## Configuration

The adapter declares no Naravel options or configuration section. The quick start's `ConnectionStrings:Accounts` is the application's standard connection-string entry, read by `GetConnectionString("Accounts")`; its value must be accepted by the EF Core provider selected by the application.

## Limits and errors

- Begin, commit, and roll back transactions on the `DbContext`. A database borrowed from it refuses to start its own transaction with `InvalidOperationException`: `A database borrowed from a DbContext does not start transactions: neither side commits a transaction it did not begin. Start it on the DbContext (context.Database.BeginTransactionAsync); the query builder joins it automatically.`
- The adapter supports relational SQLite, SQL Server, PostgreSQL (Npgsql), and MySQL providers. Entities, migrations, and change tracking remain EF Core responsibilities.

## Related packages

- [`Naravel.Database`](https://github.com/km-arc/Naravel/blob/main/docs/nuget/Naravel.Database.md) — query builder, named connections, and raw SQL.
- [Database guide](https://github.com/km-arc/Naravel/blob/main/docs/en/database.md#one-transaction-for-ef-core-and-the-query-builder)
