# Database (query builder)

`Naravel.Database` is the Laravel-style query builder for .NET: named connections, a fluent builder, and parameter-bound SQL on SQLite, MySQL, PostgreSQL and SQL Server. EF Core stays the tool for entities and migrations; this package is for the "just run a query" path, with Dapper for fast execution and **no SqlKata**.

Decisions: [PDR-022](../pdr/en/PDR-022-database-query-builder.md).

> **What exists today.** Connections, the manager, the SQLite, MySQL, PostgreSQL and SQL Server drivers, the connection seam, the query builder that **compiles** SQL for all four dialects (`ToSql`, `ToRawSql`, `GetBindings`), and execution. **Running** it (`GetAsync`, `FirstAsync`, `SoleAsync`, `ValueAsync`, `FindAsync`, `PluckAsync` and raw SQL through `IDatabase`) works on all four databases, proven by one shared contract suite in CI; observability (meter, activity, `IQueryListener`, opt-in query log) and the test fake `DatabaseFake` work too. The where family (value, null, between, column, date part, any/all/none, pattern, full text, JSON, exists and subqueries), conditionals, joins, grouping, having and the ordering helpers all compile for the four dialects and run on them in CI, as do aggregates and existence (`CountAsync`, `MinAsync`, `MaxAsync`, `SumAsync`, `AvgAsync`, `ExistsAsync`), chunking (`ChunkAsync`, `ChunkByIdAsync`, `EachAsync`) and streaming (`CursorAsync`, `LazyAsync`, `LazyByIdAsync`), and writes (insert, update, upsert, delete, truncate and returning); transactions follow. The method-by-method plan is in [roadmap/QUERY-BUILDER-COVERAGE.md](../../roadmap/QUERY-BUILDER-COVERAGE.md). Nothing here pretends otherwise. **One call does not mean the same thing on every engine:** read [database-dialects.md](database-dialects.md) (upsert key semantics, returning, locks, full text, JSON, error contract) before relying on portability.

## Quickstart

A minimal API on in-memory SQLite: one table, one insert, one query. Apart from the package, nothing needs to be installed or started.

```sh
dotnet add package Naravel.Database.Sqlite
```

`Naravel.Database.Sqlite` brings `Naravel.Database` with it. For a server database install its driver instead (see [Server drivers](#server-drivers)).

```json
{ "Database": { "Default": "main", "Connections": { "main": { "Driver": "sqlite", "Path": ":memory:" } } } }
```

```csharp
using Naravel.Database;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelDatabase(builder.Configuration);
builder.Services.AddNaravelSqliteDatabase(builder.Configuration);   // after AddNaravelDatabase

var app = builder.Build();

// IDatabase is a singleton, so it can be used before the app starts. An in-memory database lives as long as the application runs.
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

`POST /notes` with `{"title": "Buy milk"}` answers `201 Created`, and `GET /notes` then returns one object with `id` 1, `title` `Buy milk` and `done` 0. Each row is a dictionary keyed by column name, and SQLite hands integers back as `long`; see [Running queries](#running-queries).

A connection takes either `Path` (a file, or `:memory:`) or a full `ConnectionString`. There is deliberately **no built-in default**: with nothing configured, asking for the default connection throws instead of silently creating a database.

## Using it

- `DatabaseManager.Connection(name)` returns the named connection definition (`IDatabaseConnection`: `Name`, `Dialect`, `OpenConnectionAsync`). Laravel: `DB::connection($name)`.
- `DatabaseManager.Extend(name, factory)` adds a connection at run time; changing `Database:Connections:<name>` in configuration rebuilds only that connection; unrelated keys change nothing.
- `IConnectionScope.AcquireAsync(name)` returns an `IConnectionLease` (`Connection`, `Transaction`, `OwnsConnection`) that every query goes through. Dispose the lease when done.
- `:memory:` databases keep their data while the application runs, and two connection names never share one.

## Try it

`samples/Naravel.Sample` has a runnable demo at `/database` on in-memory SQLite: conditions added per request parameter, bound values shown next to the SQL, a column name rejected at the call, `WhereYear`, `FindAsync` and the query log. See [the sample README](../../samples/Naravel.Sample/README.md).

## Running queries

```csharp
public class UserService(IDatabase db)
{
    public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ActiveAsync(CancellationToken ct) =>
        db.Table("users").Where("active", true).OrderBy("name").GetAsync(ct);

    public Task<UserRow?> ByEmailAsync(string email, CancellationToken ct) =>
        db.Table("users").Where("email", email).FirstAsync<UserRow?>(ct);
}
```

`IDatabase` is registered by `AddNaravelDatabase` for the default connection; `db.Connection("reports")` gives one bound to another name. `db.Table(...)` returns a `Query` that is already connected. A query created with `Query.For(dialect)` only compiles SQL and throws a clear `InvalidOperationException` if you try to run it.

| Method | Returns | Laravel |
|---|---|---|
| `GetAsync()` / `GetAsync<T>()` | all rows, as dictionaries or as `T` | `get` |
| `FirstAsync()` / `FirstAsync<T>()` | the first row, or `null` / default | `first` |
| `SoleAsync()` / `SoleAsync<T>()` | exactly one row; `RecordsNotFoundException` for none, `MultipleRecordsFoundException` for more | `sole` |
| `ValueAsync<T>(column)` | one column of the first row, or default | `value` |
| `FindAsync(id, keyColumn = "id")` / `FindAsync<T>(...)` | the row with that key, or `null` / default | `find` |
| `PluckAsync<T>(column)` | one column of every row | `pluck` (no key argument yet) |

Raw SQL goes through `IDatabase` with `?` placeholders (each becomes a bound parameter; write `??` for a literal question mark; a wrong number of values throws `ArgumentException` before anything runs):

```csharp
var rows  = await db.SelectAsync("select * from users where votes > ?", [100], ct);        // Laravel: DB::select
var count = await db.ScalarAsync<long>("select count(*) from users", cancellationToken: ct);               // DB::scalar
await db.StatementAsync("update users set votes = ? where id = ?", [0, 7], ct);             // DB::statement
var rowsChanged = await db.AffectingStatementAsync("delete from users where votes = ?", [0], ct); // DB::affectingStatement
await db.UnpreparedAsync("create table t (id integer primary key)", ct);                    // DB::unprepared (no placeholders)
```

Things to know:
- **Two ways to read rows.** Without a type argument the rows are read straight from the `DbDataReader` into case-insensitive dictionaries (fast, trim and AOT safe; values keep the provider's raw type, for example SQLite returns integers as `long` and dates as text). With `<T>` Dapper maps the row, which is **not trim or AOT safe**. Naravel registers no global Dapper type handler; Dapper 2.1.86 and newer maps `DateOnly` and `TimeOnly` itself on .NET 8 and 10.
- **Parameter types.** `bool`, `decimal`, `Guid`, `DateTime`, `DateTimeOffset`, `DateOnly`, `TimeOnly` and `byte[]` are bound with an explicit `DbType`; an enum is bound as its underlying integer; `null` is bound as `DBNull`.
- **Connections and transactions.** Each call takes a lease from the `IConnectionScope`, sets `command.Transaction` from it, and disposes it. The default scope opens and closes a pooled connection per call; a scope that lends a connection with a transaction (the one behind `TransactionAsync` and the EF Core adapter) is joined, never closed or committed. Tests prove both behaviours.
- `FirstAsync`, `SoleAsync`, `ValueAsync` and `FindAsync` work on a clone and add their own `limit`, so the original query is unchanged.
- `SoleAsync` fetches at most two rows. On SQL Server `limit` is written as `top (n)`, so no `OrderBy` is needed for these methods.

## Observability and testing

**Telemetry.** Every command is counted and timed. The meter and the activity source are both named `Naravel.Database`: counters `naravel.database.queries` and `naravel.database.failures`, histogram `naravel.database.query.duration` (ms), and one activity `naravel.database.query` per command. Tags are the **connection name and the operation kind** (`select`, `scalar`, `statement`) only. SQL text and values never go into telemetry, so it is safe to ship to a shared collector.

```csharp
builder.Services.AddOpenTelemetry().WithMetrics(m => m.AddMeter("Naravel.Database")).WithTracing(t => t.AddSource("Naravel.Database"));
```

**Listeners (`DB::listen`).** Implement `IQueryListener` and register it in DI; it receives a `QueryExecuted` (connection, operation, SQL with `@p0` markers, bindings, duration, exception) after every command, including failed ones. Listeners run on the calling thread, so keep them fast. An exception thrown by a listener is swallowed, so a broken logger can never fail a query. Listeners are resolved once, when `IDatabase` is first resolved.

**Query log (`enableQueryLog`).** Opt in with `services.AddNaravelDatabaseQueryLog()` and inject `QueryLog`: `Entries`, `Clear()`, `Enabled`. It keeps the last 1000 entries (configurable) and holds bound values, so use it in development and tests, not production.

**`DatabaseFake`.** For tests that do not need a database, inject `new DatabaseFake()` where `IDatabase` is expected. `Table(...)` compiles real SQL for the dialect you pass (SQLite by default), so you can assert on the SQL and the bindings:

```csharp
using Naravel.Database.Testing;

// Your own class: it only needs IDatabase, so a fake or a real database can stand in.
public sealed class LeaderboardService(IDatabase db)
{
    public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> TopAsync(int minVotes, CancellationToken ct = default) =>
        db.Table("users").Where("votes", ">=", minVotes).OrderByDesc("votes").Limit(10).GetAsync(ct);
}

// In a test:
var fake = new DatabaseFake().ReturnRows([new Dictionary<string, object?> { ["id"] = 1 }], sqlContains: "from \"users\"");
var rows = await new LeaderboardService(fake).TopAsync(10);
fake.AssertExecuted(q => q.Sql.Contains("\"votes\" >=") && (int)q.Bindings[0]! == 10);
```

Set results with `ReturnRows`, `ReturnObjects<T>` (for `GetAsync<T>`), `ReturnScalar` and `ReturnAffected`; the latest matching set-up wins, and anything not set up returns no rows, the default value or 0 affected rows. Assert with `AssertExecuted`, `AssertExecutedCount` and `AssertNothingExecuted`. The fake does not execute SQL, so behaviour that depends on a real engine needs a SQLite or server test.

**A real database in a test.** SQLite in memory needs no server: build a provider with `Path` set to `:memory:` (the registration of the Quickstart), create the tables the test needs, and dispose the provider at the end. The data lives as long as the provider, and two providers, like two connection names, never share one database, so tests do not see each other's rows. Raw `IDatabase.UnpreparedAsync` and `StatementAsync` are the quickest way to create and fill a table in a test. Server drivers are tested against a real server only when its connection string is set (see [Running the database tests](#running-the-database-tests)).

## The query builder

```csharp
var query = Query.For(DatabaseDialect.Postgres)
    .Table("users")
    .Select("id", "name")
    .Where("active", true)
    .Where(g => g.Where("age", ">=", 18).OrWhere("vip", true))
    .OrderByDesc("created_at")
    .Limit(10).Offset(20);

query.ToSql();       // select "id", "name" from "users" where "active" = @p0 and ("age" >= @p1 or "vip" = @p2) order by "created_at" desc limit 10 offset 20
query.GetBindings(); // [true, 18, true]
```

Available now: `Table`, `Select`, `AddSelect`, `SelectRaw`, `Distinct`; the where family: `Where`/`OrWhere`/`WhereNot`/`OrWhereNot` (column and value, with an operator, an array of pairs, or a closure group), `WhereRaw`/`OrWhereRaw`, `WhereIn`/`WhereNotIn` (values or a subquery callback), `WhereBetween`/`WhereNotBetween`, `WhereBetweenColumns`/`WhereNotBetweenColumns`, `WhereNull`/`WhereNotNull`, `WhereColumn`, `WhereDate`/`WhereMonth`/`WhereDay`/`WhereYear`/`WhereTime`, `WhereAny`/`WhereAll`/`WhereNone`, `WhereLike`/`WhereNotLike`, `WhereFullText`, `WhereJsonContains`/`WhereJsonDoesntContain`/`WhereJsonContainsKey`/`WhereJsonDoesntContainKey`/`WhereJsonLength`, `WhereExists`/`WhereNotExists`, `WhereSubquery` (each with an `or` form; bounds are bound parameters and must not be null, because `between null` never matches); `When`/`Unless`; `Join`/`LeftJoin`/`RightJoin`/`CrossJoin` with `JoinClause`; `GroupBy`, `Having` and its forms; `OrderBy`/`OrderByDesc`/`OrderByRaw`, `Latest`/`Oldest`, `InRandomOrder`, `Reorder`/`ReorderDesc`; `Limit`/`Take`, `Offset`/`Skip`; `CountAsync`, `MinAsync`, `MaxAsync`, `SumAsync`, `AvgAsync`, `ExistsAsync`, `DoesntExistAsync`; `ChunkAsync`, `ChunkByIdAsync`, `ChunkMapAsync`, `EachAsync`, `EachByIdAsync`; `CursorAsync`, `LazyAsync`, `LazyByIdAsync`, `LazyByIdDescAsync`; `InsertAsync`, `InsertOrIgnoreAsync`, `InsertGetIdAsync`, `InsertUsingAsync`; `UpdateAsync`, `UpdateAllAsync`, `UpdateOrInsertAsync`, `IncrementAsync`, `DecrementAsync`, `IncrementEachAsync`, `DecrementEachAsync`, `AllRows`, `UpsertAsync`; `DeleteAsync`, `DeleteByIdAsync`, `DeleteAllAsync`, `TruncateAsync`; `InsertReturningAsync`, `UpdateReturningAsync`, `DeleteReturningAsync`; `Union`, `UnionAll`; `FromSub`, `SelectSub`, `JoinSub`/`LeftJoinSub`/`RightJoinSub`, `JoinLateral`/`LeftJoinLateral`; `WithExpression`, `WithRecursiveExpression`; `GroupByRaw`, `HavingRaw`/`OrHavingRaw`, `FromRaw` and the `Raw` value; `SharedLock`, `LockForUpdate`; `Clone`, `Compile`, `ToSql`, `ToRawSql`, `GetBindings`. Transactions follow.

**Date parts and multi-column where.** `WhereDate`, `WhereMonth`, `WhereDay`, `WhereYear`, `WhereTime` (each with an operator form and an `or` form) compare one part of a date or time column. The four engines have no common function for this, so each grammar writes its own; the value is always a parameter:

| Method | SQLite | MySQL | PostgreSQL | SQL Server |
|---|---|---|---|---|
| `WhereDate` | `date(c)` | `date(c)` | `cast(c as date)` | `cast(c as date)` |
| `WhereMonth` / `Day` / `Year` | `cast(strftime('%m', c) as integer)` (`%d`, `%Y`) | `month(c)` / `day(c)` / `year(c)` | `extract(month from c)` | `datepart(month, c)` |
| `WhereTime` | `strftime('%H:%M:%S', c)` | `time(c)` | `cast(c as time)` | `cast(c as time)` |

Why the value is converted at the call: a `DateTime`, `DateTimeOffset` or `yyyy-MM-dd` string given to `WhereDate` becomes a `DateOnly`, and `WhereTime` takes a `TimeOnly`, `TimeSpan` (inside one day), `DateTime` or `HH:mm[:ss]` string, so every provider receives a native date or time parameter and PostgreSQL never has to compare a date with text. Month, day and year are integers and are range-checked (1-12, 1-31, 1-9999). Only `= < > <= >= <> !=` are accepted. On SQLite, dates are compared as the ISO text the provider writes, so a column that holds another text format will not match.

`WhereAny`, `WhereAll` and `WhereNone` take a list of columns, an optional operator and one value. Each column gets its own parameter (the same value repeated), so the parameter limit counts them. Any is `(a = @p0 or b = @p1)`, all joins with `and`, and none is `not (a = @p0 or b = @p1)`. An empty column list is an error at the call.

**Pattern, full text and JSON.** `WhereLike`, `WhereNotLike` (with `OrWhere...` forms) match a pattern; the pattern is always a parameter and `%` and `_` stay wildcards (they are not escaped). The default is case-insensitive; pass `caseSensitive: true` for an exact-case match. `WhereFullText` searches one or several plain columns with `FullTextMode.Natural` (plain words) or `FullTextMode.Boolean` (the engine's own boolean syntax, still bound as a value). Each grammar writes its own SQL:

| Method | SQLite | MySQL | PostgreSQL | SQL Server |
|---|---|---|---|---|
| `WhereLike` | `c like p` | `c like p` (`like binary` when case-sensitive) | `c ilike p` (`like` when case-sensitive) | `c like p` (`collate SQL_Latin1_General_CP1_CS_AS` when case-sensitive) |
| `WhereFullText` | throws `NotSupportedException` | `match(c) against (p in natural language mode)` or `in boolean mode` | `to_tsvector('english', c) @@ plainto_tsquery('english', p)` (`to_tsquery` for boolean) | `freetext(c, p)` or `contains(c, p)` |
| `WhereJsonContains` | `exists (select 1 from json_each(c, path) where value is p)` | `json_contains(c, p, path)` | `c::jsonb @> p::jsonb` | `p in (select value from openjson(c, path))` |
| `WhereJsonContainsKey` | `json_type(c, path) is not null` | `json_contains_path(c, 'one', path)` | `jsonb_path_exists(c::jsonb, path::jsonpath)` | `json_value(c, path)` or `json_query(c, path)` is not null |
| `WhereJsonLength` | `json_array_length` | `json_length` | `jsonb_array_length` | `(select count(*) from openjson(...))` |

`WhereJsonContains` and `WhereJsonDoesntContain` take any JSON-serialisable value on MySQL and PostgreSQL; SQLite and SQL Server only search for a **scalar** (string, number or boolean: `string`, `bool`, integer and floating types, `decimal`) inside a JSON array and throw `NotSupportedException` for anything else: an array, an object, and also a `Guid`, `DateTime`, `DateTimeOffset`, `char` or enum (convert it to a string or number yourself, because MySQL and PostgreSQL would serialise it to JSON text and the engines would then disagree). A `null` value is an `ArgumentNullException` on every engine (a JSON `null` cannot be searched). SQLite compares the scalar **typed** (`1` does not match `"1"`), SQL Server compares it **as text** (`"1"` can match `1`), so search with the type that is stored. The value and the path are always bound parameters. Without a path (`WhereJsonContains("col", v)`) the whole document is searched. The input contract is asserted offline by `JsonContainsContractTests` and executed by the shared contract suite. `WhereJsonContainsKey` and `WhereJsonDoesntContainKey` need a path (`data->name`). `WhereJsonLength` counts the elements of an array (SQL Server and MySQL also count the keys of an object); a negative length is an error at the call.

**JSON path columns.** A column written `data->name`, `data->list[0]` or `data->a->b` is accepted in every where method that takes a column (`Where`, `WhereNull`, `WhereIn`, `WhereBetween`, `WhereLike`, the JSON methods). The path segments must match `[letters, digits, _]` with an optional `[n]`; the path is sent **as a bound parameter** (`$."a"."b"[0]`, or a text array for PostgreSQL), never written into the SQL. Paths are not accepted in `Select`, `OrderBy`, `Table` or date parts (`NotSupportedException`). The extracted value is a comparable scalar: SQLite `json_extract`, MySQL `json_unquote(json_extract(...))`, SQL Server `json_value`, PostgreSQL `#>>` cast to `numeric` or `boolean` when the value you compare with is a number or a boolean. Limits to know: a JSON `null` is an SQL `NULL` on SQLite, PostgreSQL and SQL Server but the text `null` on MySQL, and comparing a JSON boolean on MySQL does not work (the extracted text `true` is not the number `1`), so compare it as a string there. Full-text search needs a full-text index on MySQL and SQL Server (the SQL Server test image has no full-text component, so that path is proven by compile tests only); PostgreSQL uses the `english` text search configuration.

**Exists, subqueries and conditionals.** `WhereExists`, `WhereNotExists` (with `Or` forms) take a callback that receives a new query: call `Table(...)` on it and add columns and conditions, and it becomes `exists (select ...)`. `WhereSubquery(column, op, callback)` compares a column with a scalar subquery, and `WhereIn`, `WhereNotIn` (and their `Or` forms) accept a callback that selects one column. A subquery is compiled into the same statement with the same parameter counter, so values are numbered in text order across any depth of nesting and the dialect's parameter limit counts them all; a subquery with `Limit` becomes `top (n)` on SQL Server. The subquery must name a table (`InvalidOperationException` at the call otherwise). Correlate with `WhereColumn("posts.user_id", "users.id")`. `When(condition, callback, otherwise)` and `Unless(...)` apply a callback to the same query depending on a plain `bool`, so optional filters stay in one chain. Why `WhereSubquery` has its own name: Laravel overloads `where` with a closure, but here `Where("a", null)` means `is null`, and a second overload taking a callback would silently capture a literal `null`.

**Joins.** `Join` (inner), `LeftJoin`, `RightJoin` and `CrossJoin` add a joined table, optionally with an alias (`posts as p`). The short forms take two columns (`Join("posts", "users.id", "posts.user_id")`) or two columns and an operator; the callback form receives a `JoinClause` with `On` and `OrOn` (column against column) and `Where`, `OrWhere`, `WhereNull`, `WhereNotNull`, `WhereIn` (column against a **bound value**), so a value never becomes SQL. A join needs at least one condition (`InvalidOperationException` at the call otherwise); `CrossJoin` has none. Joins are written right after `from`, before `where`, in call order, so the values of a join condition are numbered before the values of the `where` clause whatever order you called the methods in, and every join parameter counts against the dialect limit. Conditions in one join combine like `where` (`and` by default, `or` with an `Or` form, and SQL's usual `and`-before-`or` precedence applies). Joins work inside subqueries and are copied by `Clone`. Dialect notes: `RIGHT JOIN` needs SQLite 3.39 or later (the bundled `e_sqlite3` is newer; a custom older SQLite will fail at run time); `FULL OUTER JOIN`, join subqueries and lateral joins are not part of R21.

**Grouping, having and ordering helpers.** `GroupBy` takes one or more columns (qualified names allowed) and writes `group by` after `where` and before `having`. `Having`, `OrHaving`, `HavingBetween`, `OrHavingBetween`, `HavingNull`, `HavingNotNull` and their `Or` forms work like their `Where` twins; every value is a parameter. PostgreSQL and SQL Server only allow **grouped columns** in `having`, not a select alias (`SelectRaw("count(*) as n")` then `Having("n", ...)` works on SQLite and MySQL only); aggregate conditions such as `count(*) > 1` arrive with `HavingRaw` and the aggregate methods in later stages. `Latest(column = "created_at")` and `Oldest(...)` add a descending or ascending `order by`. `InRandomOrder()` writes the engine's function (`random()`, `rand()`, `newid()`). `Reorder()` removes every ordering, `Reorder(column)` and `ReorderDesc(column)` replace it with one; a bad column leaves the existing ordering untouched.

**Aggregates and existence.** `CountAsync()`, `CountAsync(column)`, `MinAsync<T>(column)`, `MaxAsync<T>(column)`, `SumAsync(column)`, `AvgAsync(column)`, `ExistsAsync()` and `DoesntExistAsync()` run on the query as built, so every `where`, join and binding applies. `Count` returns `long`; `Count(column)` skips nulls and, after `Distinct()`, counts distinct values (also `Sum`, `Avg`, `Min`, `Max`). `Sum` of nothing is `0` and `Avg`, `Min` and `Max` of nothing are `null` (use a nullable `T` for `Min`/`Max` to tell "none" from a real zero), as in Laravel. Existing `OrderBy` is ignored, because PostgreSQL and SQL Server reject an unneeded `order by` in an aggregate. A query with `GroupBy`, `Having`, `Distinct` without a column, `Limit` or `Offset` is counted as a **derived table** (`select count(*) from (select ...) as naravel_aggregate`), so the number is the rows the query would return; for `Min`, `Max`, `Sum` and `Avg` on such a query the column is read by its last segment and must be selected. `ExistsAsync` runs `select case when exists (select 1 ...) then 1 else 0 end`, which all four engines accept (SQL Server has no `select exists(...)`); columns, ordering and `Distinct` are dropped. Two engine facts: SQL Server `avg` of an integer column is an integer (cast the column in `SelectRaw` first if you need a fraction), and `sum` of a `bigint` is `numeric` on PostgreSQL, which `SumAsync` converts to `decimal`. A column is checked by the identifier grammar, so `Sum("a as b")`, `Sum("*")` and JSON paths are rejected at the call.

**Chunking.** For tables too big to load at once, `ChunkAsync(count, callback)` reads pages with `limit`/`offset` and calls `callback` with each non-empty page (a `IReadOnlyList` of rows, or of `T` with `ChunkAsync<T>`); the callback returns `true` to continue and `false` to stop, and only the current page is in memory. `ChunkAsync` **requires an `OrderBy`** (pages of an unordered query are not stable) and replaces any `Limit`/`Offset` on the query. Because offsets shift, a row inserted or deleted during the loop can be skipped or seen twice; when the table changes while you iterate (the usual reason to chunk and update), use `ChunkByIdAsync(count, callback, column: "id")`, which orders by a unique column and asks for `where id > last`, so deep pages cost the same as the first and changes behind the cursor do not matter. The column must be in the selected columns and never null (a clear `InvalidOperationException` otherwise); `ChunkByIdAsync<T>` takes a function that reads the key from a `T`. `ChunkMapAsync(map, count = 1000)` collects what `map` returns for every row (memory grows with the result), `EachAsync(callback, count = 1000)` and `EachByIdAsync(callback, count = 1000, column: "id")` call back per row and stop on `false`. Laravel's callback also receives the page number; here the callback gets the page only, because a counter in the closure does the same.

**Streaming.** `CursorAsync()` (and `CursorAsync<T>()`) returns an `IAsyncEnumerable` over **one** command: the reader stays open and each row is handed out as it is read, so memory holds one row at a time. The connection is borrowed until the loop ends, you `break`, or the token is cancelled; each of those releases the reader and the connection. Do not run other commands on the same connection while you read (SQL Server needs MARS for that, and inside a transaction scope the commands share one connection). The observer reports one command for the whole stream when it ends, so its duration includes the time you spend between rows. `LazyAsync(count = 1000)` also hands out one row at a time but reads **pages** with `limit`/`offset`, so nothing is held between pages and you can run other commands inside the loop; it needs an `OrderBy` and has the same offset caveat as `ChunkAsync`. `LazyByIdAsync(count, column: "id")` and `LazyByIdDescAsync(...)` follow a unique column (`where id > last` / `where id < last`) and are stable when rows change behind the cursor; `LazyByIdAsync<T>` and `LazyByIdDescAsync<T>` take a function that reads the key from a `T`. Arguments are checked when you call the method, the commands run as you enumerate, and stopping early asks for no further page.

**Insert.** `InsertAsync(row)` and `InsertAsync(rows)` bind every value as a parameter and return the rows inserted (Laravel returns a boolean). A row is any `IReadOnlyDictionary<string, object?>`; all rows of a batch must have exactly the columns of the first (their order may differ), a column must be a plain name (no table prefix, no alias) and an empty row inserts the column defaults (`default values`, or `() values ()` on MySQL). A batch is split so no statement passes the dialect's parameter limit (and 1000 rows on SQL Server), and **the statements run in one transaction** (the ambient one, or a new one that commits at the end), so a batch is all or nothing. No rows means no command. An insert query may carry **only a table**: a `where`, join, select, ordering or limit on it throws `InvalidOperationException`, where Laravel would ignore it silently. `InsertOrIgnoreAsync` skips rows that violate a unique key: `insert or ignore` (SQLite), `insert ignore` (MySQL, which also downgrades some other errors to warnings), `on conflict do nothing` (PostgreSQL); **SQL Server throws `NotSupportedException`**, because it has no single atomic statement for it (`MERGE` needs locking hints to be safe); use `UpsertAsync` (R23.T03) or handle the duplicate-key error. `InsertGetIdAsync<T>(row, idColumn: "id")` returns the generated key with `returning` (SQLite, PostgreSQL), `output inserted` (SQL Server) or, on MySQL, a second command `select last_insert_id()` on the same connection (`0` when the table has no auto-increment column). `InsertUsingAsync(columns, source)` writes `insert into t (columns) select ...`; the source query must be of the same dialect and its values are bound with the same numbering.

**Update.** `UpdateAsync(values)` binds every value as a parameter and returns the rows changed; `null` writes `NULL`. **It requires a `where`:** an update without one throws `InvalidOperationException`, so a forgotten `where` cannot rewrite a table (Laravel would run it). To change every row on purpose, call `UpdateAllAsync(values)` or `AllRows()` first (it survives `Clone()`). An update query may only have a table, joins and where; select, group, having, ordering, distinct, limit and offset throw. Column names are plain (no table prefix, no alias). A key such as `options->theme` sets one JSON path inside the column (`json_set` on SQLite and MySQL, `jsonb_set` on PostgreSQL, `json_modify` on SQL Server); several paths of one column combine into one assignment, the rest of the JSON is kept, a missing last key is created, but the **parent objects must already exist** (SQLite and MySQL do not create them), a `NULL` column stays `NULL` on SQLite and MySQL, and setting a path to `null` is refused on SQL Server (there `json_modify` would delete the key). A column cannot be assigned as a whole and as a path in the same update. **Joins:** MySQL writes `update t inner join o on ... set ...`, SQL Server `update t set ... from t inner join o on ...` (the alias is the update target), PostgreSQL and SQLite `update t set ... from o where ...` with **inner joins only** (a left, right or cross join throws `NotSupportedException`); because the column names are plain, a column present in both tables is ambiguous on MySQL and SQL Server, so give the table an alias or rename it. `IncrementAsync(column, amount = 1, extra)`, `DecrementAsync(...)`, `IncrementEachAsync(columns, extra)` and `DecrementEachAsync(...)` write `set col = col + ?` in one statement, so concurrent increments do not lose updates; `extra` sets other columns in the same statement; a `decimal` overload exists for decimal and floating-point columns. `UpdateOrInsertAsync(attributes, values)` looks for a row matching every attribute and inserts attributes plus values when there is none, otherwise updates it with `values`; it returns `true` when it **inserted** (Laravel always returns `true`). It is two commands and **not atomic**: put a unique key on the attributes and use `UpsertAsync` (R23.T03) when two callers can race.

**Upsert.** `UpsertAsync(rows, uniqueBy, update = null)` (or one row) inserts the rows and, where a row collides with an existing one, updates that row instead, in one statement per batch; it returns the rows affected (MySQL counts an updated row twice). `uniqueBy` names the columns that identify a row (at least one, all among the row columns) and must be covered by a **unique index** on SQLite, PostgreSQL and SQL Server; MySQL ignores it and reacts to **any** unique key of the table. `update` lists the columns to overwrite on a collision (all among the row columns); `null` overwrites every column, and an **empty list makes the call a plain insert**, so a collision then fails, as in Laravel. SQLite and PostgreSQL write `on conflict (...) do update set c = excluded.c`; MySQL **8.0.19 or later** writes `as naravel_upsert on duplicate key update c = naravel_upsert.c` (the row alias replaces the deprecated `values()` function; MariaDB is not supported); SQL Server writes `merge ... with (holdlock)`, which is atomic under concurrency, with the terminating semicolon. A batch is split at the parameter and row limits and runs in one transaction, like `InsertAsync`; inside one statement the rows must have **distinct keys**, because PostgreSQL and SQL Server refuse to change one row twice. An upsert query cannot have a table alias. Not ported: an `update` given as column expressions (`['votes' => DB::raw('votes + 1')]`); use `UpdateAsync` or `IncrementAsync`.

**Delete and truncate.** `DeleteAsync()` returns the rows deleted. **It requires a `where`:** a delete without one throws `InvalidOperationException`, so a forgotten `where` cannot empty a table (Laravel would run it). `DeleteByIdAsync(id, keyColumn: "id")` deletes one row by key; to remove every row on purpose call `DeleteAllAsync()` or `AllRows()` first. A delete query may only have a table, joins and where. **Joins:** MySQL and SQL Server write `delete t from t inner join o on ... where ...`, PostgreSQL `delete from t using o where ...` with **inner joins only** (otherwise `NotSupportedException`), and SQLite, which has no joined delete, `delete from t where rowid in (select t.rowid from t inner join ...)`, so a `WITHOUT ROWID` table cannot be used. `TruncateAsync()` empties the table and restarts its identity counter: `truncate table` on MySQL and SQL Server, `truncate table ... restart identity` on PostgreSQL, and on SQLite `delete from` plus removing the table's row from `sqlite_sequence` in one transaction (when the database has that table). **PostgreSQL does not get `cascade`** (Laravel adds it): a table that foreign keys point at cannot be truncated, so no referencing table is emptied by surprise. Truncating is DDL on most engines: MySQL cannot roll it back, and MySQL and SQL Server refuse it for a table a foreign key references. A truncate query may carry only a bare table (no alias, `where`, join or limit).

**Returning.** `InsertReturningAsync(row | rows, returning)`, `UpdateReturningAsync(values, returning)` and `DeleteReturningAsync(returning)` write like their plain forms and hand back the listed columns of every row they touched, as a list of dictionaries (the one-row insert returns the single dictionary). An insert and an update return the row as stored **after** the write, a delete as it was. SQLite and PostgreSQL write `returning a, b` after the statement; SQL Server writes `output inserted.a` (`deleted.a` for a delete) inside it. **MySQL has neither and throws `NotSupportedException`** before anything is sent: use `InsertGetIdAsync` or a following select. The write guards still apply (a `where` is required for update and delete), the columns are plain names (no table prefix, no alias), and a batch insert that would need more than one statement at the dialect's parameter or row limit throws `InvalidOperationException`, because rows cannot be returned across statements; split it yourself. SQL Server refuses a plain `output` on a table that has an enabled trigger, and SQLite needs version 3.35 or later (the bundled provider is newer). Not ported: Laravel has no returning on the query builder, so this is a Naravel addition.

**Unions.** `Union(other)` and `UnionAll(other)` add `union` and `union all`; `other` is another query of the same dialect and is **copied** when added, so later changes to it are not seen (Laravel keeps the reference). **What you call after the first `Union` applies to the whole union:** `OrderBy`, `Limit` and `Offset` then order and cut the combined rows, while the same calls made **before** it stay with the first select; `Select`, `Where`, joins and groups called later still belong to the first select. Order by an output column name (`OrderBy("name")`), not a table-qualified one. SQLite and SQL Server accept no parentheses or ordering inside a compound select, so a term with its own ordering, limit or union, and the whole union when it has an ordering or limit, is written as a derived table (`select * from (... union ...) as naravel_union order by ... limit ...`), the same shape on all four databases; the bound values keep text order across the terms. On SQL Server a limit on the union needs no ordering (`select top (n)`), an offset does. Every term must return the same number of compatible columns (the database checks). A union query can be read: `GetAsync`, `PluckAsync`, `CountAsync` and `ExistsAsync` work over the combined rows (through a derived table), and `ChunkAsync`/`LazyAsync` with an ordering work; it **cannot be written to** (insert, update, delete and truncate refuse it), and `ChunkByIdAsync` and `LazyByIdAsync` refuse it because their key filter would reach only the first select. A union is accepted as the source of `InsertUsingAsync`.

**Subqueries as a source.** `FromSub(query, alias)` selects from `(select ...) as alias` (it replaces the table, and `Table(...)` replaces it back); `SelectSub(query, alias)` adds a scalar subquery column `(select ...) as alias` to the columns already selected (when none were selected the result has only this column); `JoinSub`, `LeftJoinSub` and `RightJoinSub` join a derived table, with `(alias.col, other)`, `(alias.col, operator, other)` or a `JoinClause` callback like `Join`. The subquery is a `Query` of the same dialect and is **copied** when added; the alias is one plain identifier (no dot, no `as`, no `*`). Bound values are numbered in **text order**: the `SelectSub` values first, then `FromSub`, then each join (its subquery before its `on` values), then `where`. The where forms that take a subquery already exist: `WhereIn(column, callback)`, `WhereExists`, `WhereSubquery(column, op, callback)` and their `Or` forms. **Lateral joins:** `JoinLateral(query, alias)` and `LeftJoinLateral(query, alias)` run the subquery once per row of the tables before it, so it may refer to them (`WhereColumn("posts.user_id", "users.id")`); PostgreSQL writes `inner join lateral (...) as alias on true` (`left join lateral` for the left form), MySQL **8.0.14 or later** the same, SQL Server `cross apply (...) as alias` (`outer apply` for the left form), and **SQLite throws `NotSupportedException`** when the query is compiled. A query built on `FromSub` or with a subquery join can be read but **not written to**: insert, update, delete and truncate refuse it. Not ported: the closure forms of these methods (build the subquery as a `Query`).

**Common table expressions.** `WithExpression(name, query)` and `WithExpression(name, columns, query)` write `with name (columns) as (select ...)` in front of the statement; refer to the name as a table (`Table(name)`, a join, a subquery). Several expressions may be added and each can use the ones before it; names are plain identifiers and unique within the query. `WithRecursiveExpression(name, [columns,] query)` takes the starting rows joined with `UnionAll` to a step that selects from the name itself, which is how to walk a tree or count: MySQL, PostgreSQL and SQLite write `with recursive` (once, when any expression is recursive), SQL Server writes plain `with` because it has no `recursive` keyword and requires `UnionAll`. The query is a `Query` of the same dialect and is **copied** when added; bound values are numbered in text order, the expressions first. **Put the expressions on the outermost query:** SQL Server accepts `with` nowhere else. A count or exists hoists them to the front of its statement, a `Union` covers them as a whole, a `Union` term that has its own expressions is written as a derived table, and insert, update, delete and `InsertUsingAsync` sources refuse them because the position of `with` differs by dialect and statement. The builder does not write SQL Server's `option (maxrecursion ...)`: a recursion without its own end stops at that engine's limit of 100 levels. MySQL needs 8.0 or later. Not ported: Laravel has no CTE method in the query builder itself (it comes from a package), so these are Naravel additions.

**Raw SQL.** SQL text enters a query in exactly two ways, and nowhere else: the `*Raw` methods, and the `Raw` value. The `*Raw` methods are `SelectRaw`, `WhereRaw`/`OrWhereRaw`, `HavingRaw`/`OrHavingRaw`, `OrderByRaw`, `GroupByRaw` and `FromRaw`; each takes the text in a parameter named `sql` and its values as `bindings`, where every `?` is replaced by one bound parameter in order and `??` writes a literal question mark. A count that does not match throws `ArgumentException`. `FromRaw(sql, bindings)` writes the text after `from` (a table function, a derived table with its alias) and replaces the table; a query built on it can be read but not written to. `new Raw(sql, bindings)` is the same text **used as a value**: `Where("votes", ">", new Raw("avg_votes + ?", 1))`, an update value `["votes"] = new Raw("votes + ?", 1)` (Laravel's `DB::raw`), an insert value, a `between` bound. Its bindings are parameters too and keep text order; a raw value in a batch insert counts as one parameter when the batch is split, so a raw value with several bindings can push a statement over the dialect's limit, which is reported as an `InvalidOperationException`. Every other string a method takes is a **value** (always bound) or an **identifier** (validated against the frozen grammar and quoted); operators and directions come from fixed lists. A test reads the public API by reflection and fails when a string parameter named anything but a known value or identifier name appears, or when SQL text enters through a method that is not `*Raw`. The text is never translated between dialects, and **must never be built from user input**: pass user values as bindings.

**Debugging.** `ToSql()` returns the select's SQL with `@p0`, `@p1`, ... markers, exactly what the query sends; `GetBindings()` returns the values in marker order (the index is the marker number); both compile again on every call and change nothing. `ToRawSql()` writes every value in as a literal escaped for the dialect (quotes doubled, backslashes doubled on MySQL, `N'...'` on SQL Server, binary as hexadecimal, ISO dates, booleans as the dialect writes them, `NULL`) and is **for logs and debugging only: never execute it and never build a command from it**; what runs is always the parameterised text, and a test asserts that the executed SQL equals `ToSql()`. The literals are a faithful display, not a promise that every database reads them back identically (floating-point and time-zone details differ). Only a select can be shown this way; the write methods compile when they run, and their SQL is in the query log and in `DatabaseFake.Executed`. **Raw text may not contain `@p` followed by digits** (`@p0`, `@p12`), the names the builder gives its own parameters: such text would be bound to a generated value, or rewritten by `ToRawSql`, by accident, so every `*Raw` method and `Raw` refuse it with `ArgumentException`; write `?` placeholders instead (other `@names`, like `@param`, are fine). Laravel's `dump`, `dd`, `dumpRawSql` and `ddRawSql` are not ported (they print and stop a PHP request): use `ToRawSql()`, the query log or `DatabaseFake`.

**Locks.** `SharedLock()` (Laravel `sharedLock`) and `LockForUpdate()` (Laravel `lockForUpdate`) make the select lock the rows it reads, so that a read-then-write inside one transaction cannot race another one. MySQL (8.0 or later; MariaDB is not supported) and PostgreSQL write `for share` / `for update` at the very end of the select, after the ordering and limit; SQL Server has no such clause and writes a **table hint** right after the table and its alias, `with (rowlock, holdlock)` for a shared lock and `with (rowlock, updlock, holdlock)` for an update lock, which is what Laravel writes too. **A lock lives as long as the transaction**, so use it inside one: outside a transaction every database frees it when the statement ends and it protects nothing (the transaction API arrives with R25; the shared contract suite therefore only proves that each database accepts the SQL and returns the rows). The last call wins, `Clone()` copies the lock, a lock adds no bound values, and a lock inside a subquery (`FromSub`, `WhereIn(..., s => ...)`, `JoinSub`) stays inside it. These are refused **instead of being dropped silently**: SQLite has no row locks, so a locked query throws `NotSupportedException` naming the dialect when it is compiled; a lock on a query with `Union`/`UnionAll`, or on one of its terms, and a lock on a write (insert, update, delete, truncate, upsert, returning) throw `InvalidOperationException`; SQL Server also throws `NotSupportedException` for a lock on a `FromSub` or `FromRaw` source, because a derived table cannot take a hint. Where the lock lands is the database's rule, not the builder's: MySQL and PostgreSQL lock the rows of **every** table the select reads, SQL Server only the table named by `Table(...)` (never a joined one), and PostgreSQL refuses a lock together with an aggregate (so not with `CountAsync`), `Distinct`, `GroupBy` or the nullable side of an outer join. Not ported: Laravel's `lock('for update skip locked')` (a raw clause string; `skip locked` and `nowait` are not offered); lock the rows you need with a `where`, or run raw SQL through `IDatabase`.

**Transactions.** `db.TransactionAsync(async tx => { ... })` (Laravel `DB::transaction`) commits when the callback completes and rolls back and rethrows when it throws or is cancelled. Every query that runs inside, through `tx` or through the injected `IDatabase`, uses one connection and commits or rolls back together: the transaction flows with the call, so a repository that only has `IDatabase` joins it, and once the callback returns the injected database is outside the transaction again. `TransactionAsync` on `tx` or on the injected database inside a callback opens a **savepoint**; a failure rolls back only to it (SQL Server has no release statement, so its savepoint stays until the end). `attempts: n` runs the whole outermost callback again when the server picks it as a deadlock victim or reports a lock conflict (PostgreSQL 40P01/40001, MySQL 1213, SQL Server 1205, SQLite busy/locked); the callback must be repeatable and savepoints are never retried. `BeginTransactionAsync()` is for when begin and commit are in different places: it returns an `IDatabaseTransaction`, queries go through its `Database`, `CommitAsync` / `RollBackAsync` finish it and disposing it without a commit rolls it back; unlike the callback form it is not ambient. Not ported: `afterCommit` callbacks and the transaction level counter (nesting is savepoints). Use one transaction's database from one flow of execution at a time. Work that should take part in a transaction must be awaited before the callback returns: a task that is started in the callback and not awaited keeps the callback's context, so it still sees the transaction after the callback has returned, but the transaction has ended by then, and its first use of the injected database or of `tx` throws `InvalidOperationException` (see Errors) instead of failing later inside the provider. The same holds for the `Database` of a `BeginTransactionAsync()` transaction once it is committed, rolled back or disposed. A savepoint (a nested `TransactionAsync`) or a retry does not end the transaction it runs in. `DatabaseFake` counts commits and rollbacks.

**EF Core interop.** The package `Naravel.Database.EntityFrameworkCore` adds `dbContext.Query("table")`, which starts a query on the context's connection and its current transaction, and `db.Using(dbContext)`, which returns an `IDatabase` (builder and raw SQL) doing the same while still reaching your `IQueryListener`s and the query log. Begin and finish the transaction on the context (`dbContext.Database.BeginTransactionAsync()`); the builder joins it, so an EF `SaveChanges` and a builder write commit or roll back together. Neither side commits or rolls back a transaction it did not start: the adapter never ends the context's transaction, and `TransactionAsync` / `BeginTransactionAsync` on a borrowed database throw. Supported providers: SQLite, SQL Server, PostgreSQL (Npgsql) and MySQL. Entities, migrations and change tracking stay in EF Core.

**Pagination.** `PaginateAsync(page, perPage)` (Laravel `paginate`) runs one count and one page query and returns the `Paginated<T>` of [docs/en/pagination.md](pagination.md) with totals and `data`/`links`/`meta`; `SimplePaginateAsync` (`simplePaginate`) reads one extra row instead of counting and returns a `SimplePaginated<T>`; `CursorPaginateAsync(perPage, cursor, column = "id", descending = false)` (`cursorPaginate`) asks for the rows after the last one seen (`where id > last`) and returns a `CursorPaginated<T>` whose `NextCursor` and `PreviousCursor` walk forward and back. Each has a typed overload (`PaginateAsync<T>`), and the page size is capped at 100 by `PaginationOptions`. The offset forms need an `OrderBy` (an unordered page is not stable) and replace any `Limit` or `Offset`; a page past the end is empty with the right totals. The cursor form follows one unique, never-null column that is in the selected columns (a number, string, `DateTime` or `DateTimeOffset`; other types are refused), replaces the ordering, refuses unions, and stays stable while rows are inserted; a malformed or forged cursor throws `InvalidCursorException`. Everything runs on all four dialects in the shared contract suite.

**Debugging.** Three helpers compile the query without running it and without changing it. `ToSql()` is the text sent to the database, with `@p0`, `@p1`... markers (Laravel `toSql`); `GetBindings()` is the values in marker order (`getBindings`); `ToRawSql()` writes every value into the text as a literal (`toRawSql`). **`ToRawSql()` is for logs and debugging only: never execute it.** It is a display form built by substitution, so it cannot promise what the database would do: text is quoted with `'` doubled (MySQL also doubles the backslash, SQL Server text gets the `N` prefix), booleans are `1`/`0` or `true`/`false` on PostgreSQL, `null` is `NULL`, binary is `x'..'`, `0x..` or `'\x..'`, and dates, times, `Guid` and enums are written invariantly (a `*Raw` text containing `@p<digits>` is refused when it is added, so it cannot be mistaken for a marker), and a string compared with a number or a date with a time zone may behave differently when pasted into a console. To run a query use `GetAsync` and the other methods (they bind the values), or pass `ToSql()` with `GetBindings()` to your own command. All three throw what `Compile()` throws (a missing table, a SQL Server `Offset` without `OrderBy`, a lock on SQLite). Not ported: `dump`, `dd`, `dumpRawSql` and `ddRawSql`, which are PHP debug output; write the helpers to your logger, or turn on the query log of `IDatabase`.

**Safety rules, enforced at the call:**
- Values are **always** parameters (`@p0`, `@p1`, ...), on every dialect. Nothing a caller passes as a value can become SQL. `ToRawSql()` writes values in for logging only; never execute it.
- Identifiers (tables, columns, aliases) must match `[letter or _][letter, digit, _ or $]*`, at most 128 characters, in the forms `col`, `table.col`, `schema.table.col`, `*`, `table.*` and `source as alias`. Persian names work. Anything else throws `ArgumentException` immediately. The grammar is frozen by PDR-022 A3; loosening it needs a PDR amendment.
- Operators come from an allow-list. An operator another dialect has (for example `ilike` on SQLite) throws `NotSupportedException` instead of generating wrong SQL.
- SQL text is only possible through the `*Raw` methods (`?` is a bound parameter, `??` a literal question mark), so unsafe code is easy to grep for.
- Each statement is checked against the dialect's parameter limit (SQL Server 2098, SQLite 32766, MySQL and PostgreSQL 65535). Over the limit throws `InvalidOperationException` with the dialect, limit and count.

**Dialect differences handled for you:** quoting (`"x"`, `` `x` ``, `[x]`), `limit`/`offset` versus SQL Server `top (n)` and `offset ... fetch` (SQL Server requires `OrderBy` when `Offset` is used and says so), and offset without limit (`limit -1` on SQLite, a maximum `limit` on MySQL).

## One transaction for EF Core and the query builder

An EF Core write and a query-builder write can commit or roll back together, because the builder can run on the `DbContext`'s own connection and its current transaction (`Naravel.Database.EntityFrameworkCore`). A typical use: change tracking and entities in EF Core, and an atomic `Balance = Balance - @amount` or a bulk statement in the builder, in one unit of work.

```csharp
using Microsoft.EntityFrameworkCore;
using Naravel.Database.EntityFrameworkCore;      // adds dbContext.Query("table")

public sealed class Account
{
    public int Id { get; set; }
    public long Balance { get; set; }            // minor units (cents): integers keep the arithmetic exact on every provider
}

public sealed class TransferRecord
{
    public int Id { get; set; }
    public int FromId { get; set; }
    public int ToId { get; set; }
    public long Amount { get; set; }
    public DateTimeOffset At { get; set; }
}

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();           // table "Accounts" (EF's default name)
    public DbSet<TransferRecord> Transfers => Set<TransferRecord>();
}

public sealed class TransferService(AppDbContext db)
{
    public async Task TransferAsync(int fromId, int toId, long amount, CancellationToken ct)
    {
        // EF Core owns the transaction. The builder only joins it and never commits or rolls it back.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // Query builder: one guarded, atomic statement,
        // UPDATE Accounts SET Balance = Balance - @amount WHERE Id = @id AND Balance >= @amount
        var debited = await db.Query("Accounts")
            .Where("Id", fromId)
            .Where("Balance", ">=", amount)
            .DecrementAsync("Balance", amount, cancellationToken: ct);
        if (debited == 0)
            throw new InvalidOperationException("Unknown account or insufficient funds.");   // no Commit: disposing rolls back

        var credited = await db.Query("Accounts")
            .Where("Id", toId)
            .IncrementAsync("Balance", amount, cancellationToken: ct);
        if (credited == 0)
            throw new InvalidOperationException("Unknown destination account.");

        // EF Core: a tracked entity, saved on the same connection and in the same transaction.
        db.Transfers.Add(new TransferRecord { FromId = fromId, ToId = toId, Amount = amount, At = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(ct);

        await transaction.CommitAsync(ct);       // the two builder updates and the EF insert become visible together
    }
}
```

```csharp
// Program.cs: only EF Core needs registering for dbContext.Query(...)
builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(builder.Configuration.GetConnectionString("Default")));
builder.Services.AddScoped<TransferService>();
```

If you also want the builder's queries to reach your `IQueryListener`s and the query log, register Naravel's database as usual and use `IDatabase.Using(context)` instead; it returns an `IDatabase` (builder and raw SQL) bound to the context's connection and transaction:

```csharp
public sealed class AuditService(AppDbContext db, IDatabase naravel)
{
    public async Task RecordAsync(string what, CancellationToken ct)
    {
        var borrowed = naravel.Using(db);        // same connection and current transaction as `db`
        await borrowed.Table("AuditLog").InsertAsync(new Dictionary<string, object?> { ["What"] = what }, ct);
    }
}
```

Test it against an in-memory SQLite database. Keep one connection open: the context and the builder must run on that same connection.

```csharp
[Fact]
public async Task A_transfer_that_fails_changes_nothing()
{
    await using var connection = new SqliteConnection("DataSource=:memory:");
    await connection.OpenAsync();
    await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
    await db.Database.EnsureCreatedAsync();
    db.Accounts.AddRange(new Account { Id = 1, Balance = 50 }, new Account { Id = 2, Balance = 0 });
    await db.SaveChangesAsync();

    var service = new TransferService(db);
    await Assert.ThrowsAsync<InvalidOperationException>(() => service.TransferAsync(1, 2, 80, CancellationToken.None));

    Assert.Equal(50, (await db.Accounts.AsNoTracking().SingleAsync(a => a.Id == 1)).Balance);
    Assert.Empty(await db.Transfers.AsNoTracking().ToListAsync());
}
```

Rules that keep this correct:

- **Begin and finish the transaction on the context** (`db.Database.BeginTransactionAsync()`, `CommitAsync`). The builder only *joins* the transaction that is current when each command runs, so begin it **before** the first builder call. It never commits or rolls back a transaction it did not start, and `TransactionAsync` / `BeginTransactionAsync` on a borrowed `IDatabase` throw `InvalidOperationException`.
- **The builder bypasses EF change tracking.** An `Account` entity you already loaded does not see a builder update until you reload it (`ReloadAsync`) or read it with `AsNoTracking()`.
- **Use the table and column names EF maps** (by default the `DbSet` property name and the property names). Entities, migrations and change tracking stay in EF Core.
- With a **retrying execution strategy** (for example `EnableRetryOnFailure` on SQL Server) EF requires a manual transaction to run inside `db.Database.CreateExecutionStrategy().ExecuteAsync(...)`, which re-runs the whole block: keep it repeatable.
- Store money as integer minor units. SQLite has no decimal type, so decimal arithmetic in SQL is not exact there.
- Supported providers: SQLite, SQL Server, PostgreSQL (Npgsql) and MySQL.

## Errors

The messages below are the ones in the source. .NET adds ` (Parameter 'name')` to the message of an argument exception, which the tables leave out. The portable list of what each bad input does on every dialect is the [error contract](database-dialects.md#error-contract-portable-offline-every-dialect).

**Setup.**

| When | Exception and message |
|---|---|
| The default connection is asked for (`db.Table(...)` on the injected `IDatabase`, `DatabaseManager.Connection()`) and `Database:Default` is not set | `InvalidOperationException`: `No default driver is configured for IDatabaseConnection. Set the 'Default' option or pass a driver name explicitly.` |
| A connection name that is not configured | `DriverNotRegisteredException` (derives from `InvalidOperationException`, namespace `Naravel.Foundation`): `Driver 'reports' is not registered for IDatabaseConnection. Available drivers: main.` The list holds the configured names, or `(none)`. `db.Connection("reports")` itself does not check; `Table(...)` does. |
| An `sqlite` connection with neither `Path` nor `ConnectionString` | `InvalidOperationException`: `The sqlite database connection 'main' needs either 'ConnectionString' or 'Path' in its configuration section.` Raised when the connection is first resolved, which `Table(...)` does. |
| A `mysql`, `pgsql` or `sqlserver` connection without `ConnectionString` | `InvalidOperationException`: `The mysql database connection 'main' needs 'ConnectionString' in its configuration section.` (`pgsql` and `sqlserver` in place of `mysql` for those drivers) |

**Building a query.** These need no database and are raised at the call or at `ToSql()`.

| When | Exception and message |
|---|---|
| An operator that only another dialect has | `NotSupportedException`: `The operator 'ilike' is not supported by the Sqlite dialect.` |
| An operator that is not in the allow-list | `ArgumentException`: `'drop' is not an allowed operator.` |
| A table or column name that is not an identifier | `ArgumentException`: `'users; drop table x' is not a valid identifier. Use letters, digits and underscores in 'name', 'table.name', 'schema.table.name' or 'source as alias'; use a Raw method for anything else.` Long names are cut at 64 characters with `...`. |
| `Offset` without `OrderBy` on SQL Server | `InvalidOperationException`: `SQL Server needs OrderBy(...) when Offset or Skip is used, because OFFSET ... FETCH requires ORDER BY.` |
| More values than the dialect allows in one statement | `InvalidOperationException`: `The SqlServer dialect allows at most 2098 parameters per statement, but this query has 2099.` (the dialect name, its limit and the count). |
| Rows of a batch insert with different columns | `ArgumentException`, parameter `rows`: `Every row must have exactly the columns of the first row (id, name).` |
| `WhereRaw` and the other `*Raw` methods with a different number of `?` and values | `ArgumentException`, parameter `bindings`: `The raw SQL has 1 '?' placeholders but 0 bindings were given. Write '??' for a literal question mark.` |

**Running.**

| When | Exception and message |
|---|---|
| `SoleAsync` and no row matches | `RecordsNotFoundException` (derives from `InvalidOperationException`): `No record matched the query.` |
| `SoleAsync` and more than one row matches | `MultipleRecordsFoundException` (derives from `InvalidOperationException`): `More than one record matched the query.` |
| `UpdateAsync` without a `where` | `InvalidOperationException`: `This update has no where, so it would change every row. Add a Where(...), or call AllRows() or UpdateAllAsync to confirm that you mean every row.` |
| `DeleteAsync` without a `where` | `InvalidOperationException`: `This delete has no where, so it would remove every row. Add a Where(...), or call AllRows() or DeleteAllAsync to confirm that you mean every row, or TruncateAsync to empty the table and reset its counter.` |
| `ChunkAsync` on a query without `OrderBy` | `InvalidOperationException`: `Chunking with offset needs an OrderBy: pages of an unordered query are not stable. Add OrderBy(<unique column>), or use ChunkByIdAsync.` `LazyAsync` and the offset forms of pagination say the same and name `LazyByIdAsync` or `CursorPaginateAsync`. |
| `IDatabase.SelectAsync` and the other raw methods with a different number of `?` and values | `ArgumentException`, parameter `bindings`: `The SQL has 1 placeholder(s) but 0 binding(s) were given. Use '??' for a literal question mark.` |
| A query that was started with `Query.For(...)` is run | `InvalidOperationException`: `This query is not connected to a database. Start it with IDatabase.Table(...) instead of Query.For(...), which only compiles SQL.` |

**Transactions.**

| When | Exception and message |
|---|---|
| `BeginTransactionAsync()` inside a `TransactionAsync` callback, or inside any transaction of this connection that Naravel started | `InvalidOperationException`: `Already inside a transaction. Use TransactionAsync on this database to open a savepoint.` |
| A transaction on a connection that already has one Naravel did not start (for example EF Core's) | `InvalidOperationException`: `This connection is already in a transaction that Naravel did not start (for example from EF Core); neither side commits a transaction it did not begin.` |
| `Connection(name)` on the database a `TransactionAsync` callback receives, with a name other than the one the transaction was started on (a transaction started on the default connection has no name, so every name counts as another one) | `InvalidOperationException`: `A transaction is bound to one connection; start a new transaction on the other connection instead.` |
| `CommitAsync` or `RollBackAsync` after the transaction was finished | `InvalidOperationException`: `The transaction was already committed or rolled back.` |
| Any use of the injected database or of `tx` by work that outlived the transaction (a task started in the callback and not awaited), or of the `Database` of a finished `BeginTransactionAsync()` transaction | `InvalidOperationException`: `The transaction has already ended (it was committed, rolled back or disposed), so its database cannot be used any more. Work that should take part in a transaction must be awaited before the TransactionAsync callback returns.` |
| `attempts` below 1 | `ArgumentOutOfRangeException`, parameter `attempts` |

**`DatabaseFake`.** `AssertExecuted()` with nothing run says `Expected a database command to run, but none did.`; with a predicate that matches nothing, `No database command matched the predicate; 1 command(s) ran:` and the commands. `AssertExecutedCount(2)` says `Expected 2 database command(s), but found 1:` and the commands, and `AssertNothingExecuted()` says `Expected no database command, but 1 ran:` and the commands. All are `InvalidOperationException`.

`tests/Naravel.Database.Tests/DocsExampleTests.cs` runs the Quickstart, the `DatabaseFake` example and every message above except one: the transaction that EF Core started. That one comes from the source and is not run there. Change one, change the other.

## How it works and why

**Why one `@pN` marker style everywhere.** SQLite, MySQL, PostgreSQL and SQL Server drivers all accept named parameters, and Dapper binds by name, so one style keeps every grammar identical and every test a plain string comparison. A positional `?` style would need a different marker per driver.

**Why a large `IN` list is not split.** The obvious fix (several `IN` groups joined by `OR`) does not reduce the parameter count, so the statement would still fail. The builder throws a clear error instead; a one-parameter strategy is proposed in PDR-022 A7.

**Why `Raw` is a method suffix, not a type, for now.** Every raw escape hatch is a `*Raw` method. A raw *value* type (Laravel's `DB::raw` inside `update`) is only needed for writes and arrives with them.

## How the connection seam and drivers work

**Connection seam (PDR-022 A1).** Queries never open connections themselves; they ask an `IConnectionScope` for a lease. The default scope is a plain pool (a fresh pooled connection per lease, no transaction, closed on dispose). Transactions work by other scopes taking its place, **without changing any signature**: the ambient scope behind `TransactionAsync` and the EF Core scope (R25). This is why the seam is built first: a builder that opens its own connections cannot join a transaction afterwards without a breaking change.

**Why `Database:Connections` and not `Stores`.** It reads like Laravel's `config/database.php`. Internally it is the same dictionary the shared `Manager` uses, so `Extend`, reload and error messages behave exactly like Cache, Queue and Mail.

**In-memory SQLite.** SQLite deletes an in-memory database when its last connection closes, and the builder opens one connection per operation. The driver therefore switches `:memory:` and `Mode=Memory` definitions to a uniquely named shared-cache database and keeps one connection open until the driver is disposed. Without this, a test that creates a table and then queries it would see an empty database.

**Security of the driver package.** `Microsoft.Data.Sqlite` brings `SQLitePCLRaw.lib.e_sqlite3` 2.1.11, which has advisory CVE-2025-6965. The repository pins the patched 2.1.14 directly, because the build treats warnings as errors.

## Server drivers

| Package | `Driver` value | Provider | Registration |
|---|---|---|---|
| `Naravel.Database.Sqlite` | `sqlite` | Microsoft.Data.Sqlite | `AddNaravelSqliteDatabase` |
| `Naravel.Database.MySql` | `mysql` | MySqlConnector | `AddNaravelMySqlDatabase` |
| `Naravel.Database.Postgres` | `pgsql` | Npgsql | `AddNaravelPostgresDatabase` |
| `Naravel.Database.SqlServer` | `sqlserver` | Microsoft.Data.SqlClient | `AddNaravelSqlServerDatabase` |

```json
{ "Database": { "Default": "main", "Connections": {
  "main": { "Driver": "pgsql", "ConnectionString": "Host=localhost;Database=app;Username=app;Password=..." },
  "reports": { "Driver": "mysql", "ConnectionString": "Server=localhost;Database=reports;User ID=app;Password=..." } } } }
```

Install only the packages you use, register each after `AddNaravelDatabase`, and name connections freely: one application can use several databases at once (`db.Table("t", "reports")`). Keep passwords out of source: set `Database__Connections__main__ConnectionString` in the environment. Connection pooling is the provider's; a disposed lease returns its connection to the pool.

### Connection strings

| Driver | Example | Notes |
|---|---|---|
| `sqlite` | `Path` = `app.db` or `:memory:` | A file path, not a connection string. `:memory:` becomes a shared in-memory database that lives as long as the driver. |
| `mysql` | `Server=localhost;Port=3306;Database=app;User ID=app;Password=...` | MySqlConnector. With MySQL 8 and no TLS add `AllowPublicKeyRetrieval=true` (local and CI only). |
| `pgsql` | `Host=localhost;Port=5432;Database=app;Username=app;Password=...` | Npgsql. |
| `sqlserver` | `Server=localhost,1433;Database=app;User Id=app;Password=...;TrustServerCertificate=true` | Microsoft.Data.SqlClient. `TrustServerCertificate=true` is for a local or test server with a self-signed certificate; do not use it against production. |

### Dialect matrix

The same builder call compiles differently per database. Everything below is proven by the contract suite on all four.

| | SQLite | MySQL | PostgreSQL | SQL Server |
|---|---|---|---|---|
| Identifier quotes | `"name"` | `` `name` `` | `"name"` | `[name]` |
| Parameter marker | `@p0` | `@p0` | `@p0` | `@p0` |
| `Limit(n)` | `limit n` | `limit n` | `limit n` | `top (n)`, or `fetch next n rows only` with `Offset` |
| `Offset` without `Limit` | `limit -1 offset n` | `limit 18446744073709551615 offset n` | `offset n` | `offset n rows`, needs `OrderBy` |
| Booleans in `ToRawSql` | `1` / `0` | `1` / `0` | `true` / `false` | `1` / `0` |
| Most parameters per statement | 32766 | 65535 | 65535 | 2098 (limit 2100) |
| Extra operators | none | `<=>`, `regexp`, `rlike` and their `not` forms | `ilike`, `~`, `~*`, `!~`, `!~*`, `similar to` and `not` forms | none |

An operator that exists on one dialect only throws `NotSupportedException` on the others instead of generating SQL that fails at run time. `Offset` on SQL Server without `OrderBy` throws `InvalidOperationException`, because `OFFSET ... FETCH` requires `ORDER BY`.

### R21 dialect matrix

What the where family, joins, grouping and ordering helpers do on each database. `yes` means the same call compiles and runs everywhere; a cell that says `throws` raises `NotSupportedException` naming the dialect when the query is compiled. `tests/Naravel.Database.Tests/DialectMatrixTests.cs` asserts this table: change both together.

| Feature | SQLite | MySQL | PostgreSQL | SQL Server |
|---|---|---|---|---|
| `WhereLike` / `WhereNotLike` | yes (ASCII case-insensitive) | yes | yes (`ilike`) | yes |
| case-sensitive `WhereLike` | throws | `like binary` | `like` | `collate SQL_Latin1_General_CP1_CS_AS` |
| `WhereFullText` | throws | yes, needs a full-text index | yes, `english` configuration | yes, needs a full-text index |
| `WhereJsonContains` scalar in an array | yes | yes | yes | yes |
| `WhereJsonContains` array or object value | throws | yes | yes | throws |
| `WhereJsonContainsKey`, `WhereJsonLength` | yes | yes | yes (array length) | yes |
| JSON path column (`data->a->b[0]`) in where | yes | yes (JSON booleans do not compare) | yes (cast to numeric/boolean by the compared value) | yes |
| `WhereDate`, `WhereMonth`, `WhereDay`, `WhereYear`, `WhereTime` | yes | yes | yes | yes |
| `WhereAny`, `WhereAll`, `WhereNone`, `WhereBetween`, `WhereColumn` | yes | yes | yes | yes |
| `WhereExists`, subquery where, `WhereIn` with a callback | yes | yes | yes | yes (`top (n)` inside) |
| `Join`, `LeftJoin`, `CrossJoin` | yes | yes | yes | yes |
| `RightJoin` | yes, SQLite 3.39 or later | yes | yes | yes |
| `GroupBy`, `Having` on grouped columns | yes | yes | yes | yes |
| `Having` on a select alias | yes | yes | no (database rule) | no (database rule) |
| `Latest`, `Oldest`, `Reorder` | yes | yes | yes | yes |
| `InRandomOrder` | `random()` | `rand()` | `random()` | `newid()` |

### R24 dialect matrix

What the R24 calls do on each database. A cell that says `throws` raises the named exception when the query is compiled (or, for writes, when the write is built); `tests/Naravel.Database.Tests/DialectMatrixTests.cs` asserts the `NotSupportedException` cells: change both together.

| Feature | SQLite | MySQL | PostgreSQL | SQL Server |
|---|---|---|---|---|
| `SharedLock` | throws `NotSupportedException` | `for share` (8.0 or later) | `for share` | table hint `with (rowlock, holdlock)` |
| `LockForUpdate` | throws `NotSupportedException` | `for update` | `for update` | table hint `with (rowlock, updlock, holdlock)` |
| What the lock covers | - | every table the select reads | every table the select reads | the table named by `Table(...)` only |
| Lock on a `FromSub` or `FromRaw` source | throws `NotSupportedException` | yes | yes | throws `NotSupportedException` |
| Lock on a query with `Union`, or on a write | throws `InvalidOperationException` | throws `InvalidOperationException` | throws `InvalidOperationException` | throws `InvalidOperationException` |
| Lock together with an aggregate, `Distinct` or `GroupBy` | - | allowed by the builder | database error | allowed by the builder |

### Types

Parameters are bound with a value and, where providers disagree, an explicit type. Single values read back (`ValueAsync<T>`, `ScalarAsync<T>`, `PluckAsync<T>`, `GetAsync<T>` for a simple `T`) are converted by Naravel, so the same call gives the same CLR value on every database:

| CLR type | Notes |
|---|---|
| `bool` | Read back from `bit`, `tinyint(1)`, `boolean` and SQLite integers. |
| `int`, `long`, `double`, `decimal`, `string` | Widths are converted, so `ScalarAsync<long>("select count(*) ...")` works on every database. |
| `Guid` | `char(36)` on MySQL, `uuid` on PostgreSQL, `uniqueidentifier` on SQL Server, text on SQLite. |
| `DateTime` | Bound as `datetime2` on SQL Server. PostgreSQL `timestamp` needs a non-UTC kind, `timestamptz` needs UTC. |
| `DateTimeOffset` | **Not available on MySQL** (no such column type; store a UTC `DateTime`). PostgreSQL accepts only offset 0. A `DateTime` read from a timezone-aware column is taken as UTC. |
| `DateOnly`, `TimeOnly` | Native on every server; text on SQLite. |
| `byte[]` | `blob`, `varbinary`, `bytea`. |
| enums | Written as the underlying integer; read back with `ValueAsync<MyEnum>` or as the integer. |
| `null` | Written as `NULL` and read back as `null` (the default for value types in `ValueAsync<T>`). |

Mapping to your own classes (`GetAsync<MyRow>()`) uses Dapper.

### Running the database tests

CI runs the contract suite in a separate `database` job: one parallel leg per server (a throwaway container with test-only tuning), each running only its own `Dialect` trait. It always runs on `main`, on version tags and nightly, and on a pull request only when database code, tests, shared test code, package versions, the compose file or the workflow changed. A leg fails if its tests were skipped, so a missing connection string cannot pass silently. The first run measured about 45 seconds per leg, far under the five-minute budget in PDR-022 A6.

Locally, `scripts/test-local.sh --db` (or `test-local.ps1 -Db`) starts the same three servers from `docker-compose.yml` (SQL Server needs about 2 GB of RAM) and exports `NARAVEL_TEST_MYSQL`, `NARAVEL_TEST_POSTGRES` and `NARAVEL_TEST_SQLSERVER`. Without those variables the server tests are skipped, which means **not run**, and only SQLite is checked. To run one dialect: `scripts/test-local.sh --db -- --filter "Dialect=Postgres"`.

## Not ported on purpose

- `DB::__call` forwarding to the connection: inject `IDatabase` (or the scope) instead.
- `DB::select` returning `stdClass` objects: rows are dictionaries or Dapper-mapped types. `pretend()` is replaced by `DatabaseFake`, and `listen()` by `IQueryListener`.
- Reading and writing split connections, `purge()` and `reconnect()`: connections are pooled by the provider and rebuilt on configuration change.
