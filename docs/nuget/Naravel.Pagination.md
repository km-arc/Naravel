# Naravel.Pagination

[![NuGet](https://img.shields.io/nuget/v/Naravel.Pagination.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Pagination)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Pagination.svg)](https://www.nuget.org/packages/Naravel.Pagination)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

Laravel-shaped length-aware, simple and cursor page types for .NET.

| Package | Needs | Providers |
|---|---|---|
| `dotnet add package Naravel.Pagination` | None | None |

## Quick start

```csharp
using Naravel.Pagination;

IReadOnlyList<string> rows = ["Ada", "Grace"];
var page = new Paginated<string>(rows, total: 25, currentPage: 1, perPage: 2)
    .WithPath("/people");

Console.WriteLine(page.Items.Count);
Console.WriteLine(page.LastPage);
Console.WriteLine(page.Links.First);
```

The output is `2`, `13`, and `/people?page=1`. The package describes the page only; your own code reads the rows and serializes the result.

## Tasks

### How do I make a simple page?

Use `SimplePaginated<T>` when no total is needed:

```csharp
var page = new SimplePaginated<string>(
    ["Ada", "Grace"], currentPage: 1, perPage: 2, hasMorePages: true)
    .WithPath("/people");
```

### How do I map items without changing page metadata?

Call `Map`:

```csharp
var dto = page.Map(person => new { person });
```

### How do I add application query values to links?

Use `WithQuery`:

```csharp
page = page.WithQuery([KeyValuePair.Create("order", (string?)"name")]);
```

These examples are covered by the package's page and serialization tests.

## Configuration

| Key / option | Default | Valid values |
|---|---|---|
| `PaginationOptions.MaxPerPage` | `100` | A positive integer |

## JSON shape

Length-aware pages always expose `data`, `links` and `meta`; `null` values are written rather than omitted:

```json
{
  "data": ["Ada", "Grace"],
  "links": {
    "first": "/people?page=1",
    "last": "/people?page=13",
    "prev": null,
    "next": "/people?page=2"
  },
  "meta": {
    "current_page": 1,
    "from": 1,
    "last_page": 13,
    "path": "/people",
    "per_page": 2,
    "to": 2,
    "total": 25
  }
}
```

Simple pages omit `last` and `total`. Cursor pages expose `next_cursor` and `previous_cursor`.

## Testing

The page types have public constructors, so a test can build a page without a database or fake:

```csharp
var page = new Paginated<int>([21, 22], total: 25, currentPage: 3, perPage: 10);
page.Items.Should().Equal(21, 22);
```

## Limits and errors

- `perPage` below 1 throws `ArgumentOutOfRangeException` with parameter `perPage`.
- `PaginationOptions.MaxPerPage` below 1 throws `ArgumentOutOfRangeException` with parameter `value`.
- A simple or cursor page with more than `perPage` items throws `ArgumentException` with parameter `items` and message `A page cannot hold more items than the page size.` See [SimplePaginated.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Pagination/SimplePaginated.cs):39 and [CursorPaginated.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Pagination/CursorPaginated.cs):38.
- `WithPath`, `WithPageName` and `WithCursorName` reject empty or whitespace text.

## Related packages

- [`Naravel.Pagination.EntityFrameworkCore`](https://www.nuget.org/packages/Naravel.Pagination.EntityFrameworkCore) fills pages from EF Core queries.

See the [Pagination guide](https://github.com/km-arc/Naravel/blob/main/docs/en/pagination.md) and [package source](https://github.com/km-arc/Naravel/tree/main/src/Naravel.Pagination).
