# Naravel.Pagination.EntityFrameworkCore

[![NuGet](https://img.shields.io/nuget/v/Naravel.Pagination.EntityFrameworkCore.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Pagination.EntityFrameworkCore)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Pagination.EntityFrameworkCore.svg)](https://www.nuget.org/packages/Naravel.Pagination.EntityFrameworkCore)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

EF Core adapter for length-aware, simple and cursor pagination.

| Package | Needs | Providers |
|---|---|---|
| `dotnet add package Naravel.Pagination.EntityFrameworkCore` | `Naravel.Pagination`, EF Core, and an EF provider | The provider used by the application's `DbContext` |

## Quick start

```csharp
using Naravel.Pagination;

app.MapGet("/posts", async (AppDb db, int page = 1, CancellationToken ct = default) =>
{
    var posts = await db.Posts.OrderBy(p => p.Id).PaginateAsync(page, 15, ct);
    return Results.Ok(posts.WithPath("/posts"));
});
```

The offset query executes a count and a page. `page` below 1 is treated as 1. `SimplePaginateAsync` runs without the count.

## Tasks

### How do I page a feed by cursor?

Declare the sort and unique key once:

```csharp
var feed = await db.Posts.CursorPaginateAsync(
    k => k.By(p => p.CreatedAt, descending: true).Then(p => p.Id),
    15,
    cursor,
    ct);
```

The docs test runs this against in-memory SQLite.

### How do I map the cursor to HTTP 400?

Catch `InvalidCursorException`:

```csharp
try { /* CursorPaginateAsync */ }
catch (InvalidCursorException) { return Results.BadRequest(); }
```

### How do I test without a server?

Use an open in-memory SQLite connection and the EF Core provider:

```csharp
using var connection = new SqliteConnection("Data Source=:memory:");
connection.Open();
var options = new DbContextOptionsBuilder<AppDb>().UseSqlite(connection).Options;
```

The package tests seed 25 rows and verify length-aware, simple and cursor pages.

## Configuration

No JSON configuration keys are added by this package. Provider and context configuration are EF Core's own.

## Testing

The existing in-memory SQLite docs tests cover offset, simple and keyset paging. No database service or ASP.NET server is required.

## Limits and errors

- An unordered `PaginateAsync` or `SimplePaginateAsync` query throws `InvalidOperationException`: `The query has no OrderBy. A page of an unordered query is not stable; order it, ending with a unique column.` at [PaginationQueryableExtensions.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Pagination.EntityFrameworkCore/PaginationQueryableExtensions.cs):197.
- Nullable CLR cursor keys are rejected at declaration. The exact message is `The cursor key 'Score' is nullable; cursor keys must be non-null.` in [CursorKeys.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Pagination.EntityFrameworkCore/CursorKeys.cs):96.
- EF-only optional mappings are invisible at key declaration. A CLR-nonnullable property mapped as optional and containing a null boundary value throws `InvalidOperationException`: `The cursor key 'OptionalTitle' is null on an item at the edge of the page; null key values are not supported. Use a key that is never null.` in [PaginationQueryableExtensions.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Pagination.EntityFrameworkCore/PaginationQueryableExtensions.cs):187.
- A nullable-typed key that never holds `NULL` used to work; it now throws at declaration. For migration, use a non-nullable key, normally the primary key as the final `Then(...)` tiebreaker.
- A cursor is not signed. Malformed cursors throw `InvalidCursorException`; valid but edited positions may still be accepted.

## Related packages

- [`Naravel.Pagination`](https://www.nuget.org/packages/Naravel.Pagination) contains the page types and JSON shape.

See the [Pagination guide](https://github.com/km-arc/Naravel/blob/main/docs/en/pagination.md) and [package source](https://github.com/km-arc/Naravel/tree/main/src/Naravel.Pagination.EntityFrameworkCore).
