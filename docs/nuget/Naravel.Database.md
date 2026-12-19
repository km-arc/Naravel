# Naravel.Database

[![NuGet](https://img.shields.io/nuget/v/Naravel.Database)](https://www.nuget.org/packages/Naravel.Database)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)

A fluent, parameter-bound SQL query builder with named ADO.NET connections and optional database drivers.

## Install

| Package | Needs | Providers |
|---|---|---|
| `Naravel.Database` | .NET 10; `Naravel.Foundation` | `Naravel.Database.Sqlite`, `.MySql`, `.Postgres`, or `.SqlServer` |

## Quick start

`appsettings.json`:

```json
{
  "Database": {
    "Default": "main",
    "Connections": {
      "main": { "Driver": "sqlite", "Path": ":memory:" }
    }
  }
}
```

`Program.cs`:

```csharp
using Naravel.Database;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelDatabase(builder.Configuration);
builder.Services.AddNaravelSqliteDatabase(builder.Configuration);
var app = builder.Build();
await app.Services.GetRequiredService<IDatabase>().UnpreparedAsync(
    "create table if not exists notes (id integer primary key autoincrement, title text not null, done integer not null default 0)");
app.MapPost("/notes", async (NewNote note, IDatabase db, CancellationToken ct) =>
{
    await db.Table("notes").InsertAsync(new Dictionary<string, object?> { ["title"] = note.Title }, ct);
    return Results.Created("/notes", note);
});
app.MapGet("/notes", async (IDatabase db, CancellationToken ct) =>
    await db.Table("notes").Where("done", false).OrderBy("id").GetAsync(ct));
app.Run();
public sealed record NewNote(string Title);
```

`POST /notes` inserts the note; `GET /notes` returns it as a row dictionary. The SQLite setup, insert, and query are tested by `The_quickstart_creates_a_table_inserts_a_row_and_reads_it_back` in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Database.Tests/DocsExampleTests.cs).
The HTTP endpoint wrappers are illustrative; the test executes the same schema, insert, and query against in-memory SQLite.

## Tasks

### How do I test query intent without a database?

```csharp
var fake = new DatabaseFake().ReturnRows(
    [new Dictionary<string, object?> { ["id"] = 1 }],
    sqlContains: "from \"users\"");
var rows = await new LeaderboardService(fake).TopAsync(10);
fake.AssertExecuted(q => q.Sql.Contains("\"votes\" >=") && (int)q.Bindings[0]! == 10);
```

`The_fake_example_asserts_on_the_sql_and_the_bindings` runs this pattern.

### How do I bind values in raw SQL?

```csharp
var rows = await db.SelectAsync(
    "select id from users where votes >= ?", [10]);
```

The bound placeholder form is exercised by `Raw_queries_bind_values` in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Database.Tests/DocsExampleTests.cs).

### How do I keep a broad update from running by mistake?

```csharp
await db.Table("users").UpdateAsync(new Dictionary<string, object?> { ["votes"] = 0 });
```

Without `Where`, this fails with the documented guard rather than changing every row; `Running_errors_carry_the_messages_in_the_guide` verifies it.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `Database:Default` | None; deliberately no default connection | Name of a configured connection |
| `Database:Connections:<name>:Driver` | None | `sqlite`, `mysql`, `pgsql`, or `sqlserver` when its provider is installed |
| SQLite `Path` | None | File path or `:memory:` |
| Server `ConnectionString` | None | A connection string accepted by the selected provider |

There is deliberately no built-in default connection: register the provider and set `Database:Default` before injecting `IDatabase`. `IDatabase.Table(...)` returns a connected query; `Query.For(dialect)` compiles SQL only and cannot execute it.

## Testing

`Naravel.Database.Testing.DatabaseFake` implements `IDatabase`, records SQL and bindings, and can return configured rows. It lets service tests assert query intent without opening a connection.

## Limits and errors

- An unconfigured default throws `InvalidOperationException`: `No default driver is configured for IDatabaseConnection. Set the 'Default' option or pass a driver name explicitly.`
- SQLite without a `Path` or `ConnectionString` throws `InvalidOperationException`: `The sqlite database connection 'main' needs either 'ConnectionString' or 'Path' in its configuration section.`
- `UpdateAsync` without a predicate throws `InvalidOperationException`: `This update has no where, so it would change every row. Add a Where(...), or call AllRows() or UpdateAllAsync to confirm that you mean every row.`
- Raw values use `?` placeholders and bindings; identifiers are validated separately. Dialect behavior differs; consult the [dialect guide](https://github.com/km-arc/Naravel/blob/main/docs/en/database-dialects.md) before relying on portability.

The messages above are asserted in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Database.Tests/DocsExampleTests.cs) and implemented in [DatabaseOptions.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Database/DatabaseOptions.cs) and [Query.Update.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Database/Query.Update.cs).

## Related packages

- [Database providers and dialects](https://github.com/km-arc/Naravel/blob/main/docs/en/database.md#server-drivers)
- [Database guide](https://github.com/km-arc/Naravel/blob/main/docs/en/database.md)
