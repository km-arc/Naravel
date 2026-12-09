# Review Report — Naravel.Database

## Remediation revalidation — 2026-12-09

This revalidation supersedes the initial review's OPEN / NOT RUN disposition for DBC-001, DBC-002, DBC-003 and DBC-005. The current source and regression tests were inspected on `main` at `0a88c401c9dbe4ef453ea620fc13633670d288f7`.

| Finding | Current implementation and regression evidence |
|---|---|
| DBC-001 | `Grammar.JsonText(null)` returns the JSON literal `null`. `QueryUpdateTests.Json_paths_encode_null_as_json_null_on_sqlite_mysql_and_postgres_and_refuse_sql_server` verifies SQLite/MySQL/PostgreSQL bindings and SQL Server's explicit refusal. `QueryUpdateExecutionTests.Json_path_null_writes_json_null_without_clearing_the_column` verifies the real SQLite document remains non-NULL and its member is JSON null. |
| DBC-002 | `Grammar.CompileInsertGetId` checks the final `context.Bindings.Count` after `AppendInsertValues`. `ParameterLimitTests.InsertGetId_enforces_the_parameter_limit_on_expanded_Raw_values` verifies at-limit and limit+1 expanded Raw bindings, including combined ordinary and Raw values, for all four dialects. |
| DBC-003 | `DatabaseExecutor.Prepare` rejects the reserved generated `@pN` namespace before placeholder rewriting. `QueryExecutionTests.Direct_raw_sql_rejects_reserved_parameter_markers_and_allows_other_names` checks direct `IDatabase` entry points and permits other named parameters such as `@userId`. |
| DBC-005 | `DatabaseTransaction.DisposeAsync` attempts the owned lease disposal when provider transaction disposal fails and preserves both failures in an ordered `AggregateException` when lease disposal also fails. `TransactionTests.DisposeAsync_releases_the_connection_lease_when_provider_transaction_disposal_fails` and `TransactionTests.DisposeAsync_preserves_both_exceptions_deterministically_when_transaction_and_lease_disposal_fail` verify the lease is attempted exactly once and both exceptions remain observable. |

**CI evidence:** [main CI run #48262457654](https://github.com/km-arc/Naravel/actions/runs/48262457654) on the source snapshot above completed successfully. The Ubuntu, Windows and macOS build/test jobs, MySQL, PostgreSQL and SQL Server database matrix jobs, provider integration, lease mutation tests, template smoke and `ci-ok` all passed. The tag-only NuGet publish job was skipped as expected because this was a branch push, not a version-tag event.

**Scope:** the implementation and regression tests listed above were already present in the inspected `main` snapshot. This PR does not duplicate or alter production code; it reconciles the audit report, findings tracker and architecture-veto register with the verified source/test evidence.

**Local execution:** no local .NET build or test run was performed during this revalidation. Verification claims above refer only to the cited GitHub Actions run.

## Review metadata

- Package ID: `Naravel.Database` (explicit `PackageId` in `src/Naravel.Database/Naravel.Database.csproj`).
- Source project: `src/Naravel.Database/Naravel.Database.csproj`.
- Source-review baseline: `main` at `44e957ca3db6d9f15665fc8fa070f70522c163c9`; rechecked against current `main` at `c6a7d58ffb84d885741998bb32d2082c54c4ab61`. Database core source and tests are unchanged across that range.
- Review date: 2026-11-08.
- Reviewer mode: principal-architect source and contract review; independent fresh-session review NOT RUN.
- Initial review status (2026-11-08): REVIEWED WITH FINDINGS (5 P2 architecture vetoes, 3 OBS; source inspection only). Current Database remediation disposition is recorded in the 2026-12-09 revalidation addendum above.
- Files inspected: project metadata and package references; database service/manager/connection scopes; transaction and ambient transaction lifecycle; executor and query observer; value conversion and database fake; identifier grammar; SQL compiler for select/insert/update/delete/upsert/CTE/JSON; query builder operations; PDR-022; transaction, query, hostile-input, parameter-limit, dialect-contract, fake and observability tests; English database guide and NuGet README.
- Dependency boundary: core package owns SQL compilation and ADO.NET execution, references Dapper only for complex row mapping, and has no provider-specific driver dependency.
- Verification performed: source-level transaction/lease lifecycle tracing; SQL marker and binding flow; parameter-limit coverage across compiler paths; JSON mutation compilation; fake-vs-real conversion/cancellation comparison; dialect grammar and identifier safety review.
- Verification NOT RUN: `.NET restore/build/test`, SQLite runtime suite, MySQL/PostgreSQL/SQL Server server suites, full CI, mutation testing and independent review.

## Executive assessment

- The package has a strong provider-neutral boundary: pure dialect grammars compile SQL, while an ADO.NET lease owns connection/transaction lifetime and Dapper is limited to complex row mapping.
- Identifier parsing is centralized, restrictive and covered by hostile-input tests across all four dialects. Values are parameterized; raw SQL is explicit; unsupported dialect features fail at compile time.
- The transaction design supports nested savepoints, ambient participation by the injected database, retry of recognized deadlocks, and borrowed EF Core connections. The public documentation explicitly limits concurrent use of one transaction from multiple flows.
- The four original Database defects DBC-001, DBC-002, DBC-003 and DBC-005 are now VERIFIED CLOSED with implementation and regression-test evidence; DBC-004 was already verified closed. The corresponding AV-014, AV-015, AV-016, AV-017 and AV-018 dispositions are closed. The detailed original finding descriptions below are retained as a historical record, not as statements of current defects.
- Three additional observations concern same-connection aliases in transaction-bound database views, rollback-error masking in multi-statement operations, and behavioral fidelity of the test fake.
- The initial 2026-11-08 review changed no runtime code, tests, public API, dependencies or roadmap stage. The 2026-12-09 revalidation PR changes audit documentation only.

## Findings from the initial review (historical snapshot; see the remediation revalidation addendum above for current status)

### [P2] DBC-001 — JSON-path updates cannot write JSON null on SQLite, MySQL or PostgreSQL

- Initial review remediation state (2026-11-08): OPEN; superseded by VERIFIED CLOSED in the revalidation addendum above.
- Architecture disposition: VETO AV-014 — supported JSON-path update values must include JSON null on dialects whose documented implementation can represent it; unsupported dialect behavior must fail explicitly.
- Evidence status: CONFIRMED BY SOURCE; regression reproduction NOT RUN.
- Evidence: `Query.UpdateAsync` documents that `null` writes SQL `NULL` for ordinary columns and only calls out SQL Server as refusing a JSON-path null. SQLite, MySQL and PostgreSQL `JsonSet` implementations call `JsonText(value!)`. `Grammar.JsonText(object value)` has no null case and its fallback dereferences `value.GetType()`; an explicit `null` therefore throws before SQL compilation. SQL Server intentionally throws `NotSupportedException` because `json_modify` interprets null as key deletion.
- Affected contract: `Table(...).Where(...).UpdateAsync({ ["data->path"] = null })`.
- User impact: callers cannot set a JSON member to JSON null on three of the four supported dialects, despite the documented behavior distinguishing this from SQL NULL of the whole column.
- Required correction: encode JSON null as the JSON text `null` for SQLite/MySQL/PostgreSQL; preserve SQL Server's explicit `NotSupportedException` unless the owner approves a distinct delete-key API.
- Regression tests required: compile tests asserting the JSON-null binding is the string `"null"` for SQLite/MySQL/PostgreSQL; a SQL Server test retaining the explicit unsupported exception; real SQLite execution proving the member is JSON null and the containing column is not replaced with SQL NULL.

### [P2] DBC-002 — InsertGetId bypasses the actual parameter-count limit for Raw values

- Initial review remediation state (2026-11-08): OPEN; superseded by VERIFIED CLOSED in the revalidation addendum above.
- Architecture disposition: VETO AV-015 — every compiled statement must enforce its dialect's maximum against the final expanded binding count.
- Evidence status: CONFIRMED BY SOURCE; oversized-statement execution NOT RUN.
- Evidence: `Raw` is explicitly supported as an insert value and `CompileContext.Add(Raw)` expands all of its bindings. `Grammar.CompileInsert` checks `context.Bindings.Count` after expansion, but `Grammar.CompileInsertGetId` checks only `columns.Count` before expanding the row and returns the compiled query without checking the final binding count.
- Affected contract: `InsertGetIdAsync<T>` with one or more `Raw` values containing multiple bindings.
- User impact: a generated-key insert can exceed SQL Server's or another dialect's parameter limit even though other insert paths reject the same statement at compile time; failure is deferred to the provider and the error is less deterministic.
- Required correction: check the final `context.Bindings.Count` after `AppendInsertValues`, using the same dialect-specific limit and diagnostic convention as the other compiler paths.
- Regression tests required: for each dialect, a `Raw` value whose expanded bindings equal the limit compiles and limit+1 fails; retain ordinary InsertGetId behavior and MySQL same-connection identity retrieval.

### [P2] DBC-003 — Raw IDatabase SQL can collide with reserved generated parameter markers

- Initial review remediation state (2026-11-08): OPEN; superseded by VERIFIED CLOSED in the revalidation addendum above.
- Architecture disposition: VETO AV-016 — raw SQL entry points must reject `@p` followed by digits, just as Query's `*Raw` methods and `Raw` already do.
- Evidence status: CONFIRMED BY SOURCE; provider execution NOT RUN.
- Evidence: `Query.CheckRaw` and the `Raw` constructor call `Grammar.ContainsParameterMarker` and reject `@pN`. In contrast, all direct `IDatabase.SelectAsync`, `ScalarAsync`, `StatementAsync` and `AffectingStatementAsync` paths call `DatabaseExecutor.Prepare`, which replaces each `?` with `@pN` but never checks whether the original SQL already contains that reserved marker.
- Affected contract: direct raw SQL methods when SQL contains an existing `@pN` token as well as one or more `?` placeholders.
- User impact: generated parameter names can alias an existing SQL token. For example, `select @p0, ?` with one binding becomes `select @p0, @p0`; both expressions receive the same parameter instead of preserving the caller's SQL meaning. This also makes direct raw SQL behave differently from Query raw methods.
- Required correction: reject reserved markers in `DatabaseExecutor.Prepare` before replacement, with the same clear diagnostic used by Query raw methods. Do not silently rename user SQL.
- Regression tests required: direct Select/Scalar/Statement paths reject `@p0` plus `?`; a plain SQL variable name such as `@userId` remains permitted; Query raw and direct raw SQL have the same reserved-marker rule.

### [P2] DBC-004 — Detached tasks can retain an ambient transaction scope after callback completion

- Remediation state: VERIFIED CLOSED — AD-022 option A, implemented by PR #328 (merge `010b0d7eef8f71d87056c1dd11c5138c7299b841`).
- Architecture disposition: AV-017 is fixed; a leased scope is invalidated at transaction completion and stale ambient acquisition is rejected before provider access.
- Evidence status: the targeted regressions passed in main CI run `46415126843` on commit `3107dfb751ede678dabefaf89153c02da1c98dd8`; the PR #328 merge commit is an ancestor of that main commit.
- Evidence: `AmbientTransaction` stores the scope in a static `AsyncLocal`. The fix marks the leased scope ended when the transaction completes; `LeasedTransactionScope.AcquireAsync` rejects later acquisition through a captured context with `InvalidOperationException`.
- Affected contract: injected `IDatabase` participation in `TransactionAsync` callbacks when a callback starts work that is not awaited before it returns.
- User impact: a detached task may attempt to execute against a committed/disposed connection or transaction, producing late provider errors and making background work appear to participate in a transaction that has already ended.
- Required correction (implemented): invalidate the leased scope at completion and document that work intended to participate in the transaction must be awaited before the callback returns; parent-context restoration alone does not clear child ExecutionContexts.
- Regression tests passed in the Database TRX: `Work_started_in_the_callback_and_not_awaited_is_refused_after_the_commit`, `A_database_kept_from_the_callback_is_refused_after_the_commit`, `The_database_of_a_manual_transaction_is_refused_after_the_commit_and_after_the_rollback`, `Work_that_is_awaited_inside_the_callback_still_joins_the_transaction`, `A_savepoint_and_a_retry_do_not_end_the_transaction_they_run_in`, and `The_ambient_transaction_ends_with_the_callback`.
- AD-022 option A is implemented; no owner decision remains outstanding for DBC-004.

### [P2] DBC-005 — Transaction disposal can leak its owned connection lease

- Initial review remediation state (2026-11-08): OPEN; superseded by VERIFIED CLOSED in the revalidation addendum above.
- Architecture disposition: VETO AV-018 — disposal of a transaction must release its owned connection lease even when provider transaction disposal fails.
- Evidence status: CONFIRMED BY SOURCE; fault-injection reproduction NOT RUN.
- Evidence: `DatabaseTransaction.DisposeAsync` attempts rollback when incomplete, then awaits `transaction.DisposeAsync()`, then awaits `lease.DisposeAsync()` sequentially. If provider transaction disposal throws, control never reaches lease disposal. The lease owns the pooled connection and is the resource that returns/closes it.
- Affected contract: `IDatabaseTransaction.DisposeAsync` on provider disposal failure, including commit/rollback failure paths.
- User impact: a provider exception during transaction disposal can leave the connection lease undisposed and hold a pool slot/resource until external cleanup.
- Required correction: put lease disposal in a guaranteed `finally` path; preserve the primary transaction-disposal exception if lease disposal also fails, while retaining both failures for diagnosis.
- Regression tests required: fake lease and transaction where transaction disposal throws; assert lease disposal is still attempted exactly once; test dual transaction/lease disposal failures and deterministic exception preservation.

### [OBS] DBC-006 — Transaction-bound Connection rejects aliases of the same default connection

- Evidence status: CONFIRMED BY SOURCE.
- Evidence: `DatabaseService.Connection` compares the requested name and stored `connectionName` as raw ordinal strings whenever the scope is a `LeasedTransactionScope`. The database contract also defines `null` as the default connection. If the default connection is named `main`, a transaction opened as `db.Connection("main")` rejects `tx.Database.Connection(null)`, and a transaction opened as `db` rejects `tx.Database.Connection("main")`, despite both names resolving to the same connection.
- User impact: harmless aliases of the same connection are rejected inside a transaction, while the error message suggests only a true connection switch is prohibited.
- Recommendation: compare a captured, normalized connection identity rather than the raw nullable alias; add both default-to-explicit and explicit-to-default tests. Capture the resolved identity at transaction start so a configuration reload cannot change the meaning of `null` mid-transaction.

### [OBS] DBC-007 — Multi-statement rollback failure masks the original statement failure

- Evidence status: CONFIRMED BY SOURCE.
- Evidence: `DatabaseExecutor.NonQueryManyAsync` catches a statement/commit exception and awaits `own.RollbackAsync(CancellationToken.None)` before rethrowing. If rollback also throws, the rollback exception escapes and replaces the original operation exception. The savepoint rollback path explicitly suppresses a secondary rollback exception to preserve the original, but this path does not.
- User impact: the primary SQL error can be lost precisely when the provider/connection is unhealthy.
- Recommendation: preserve the original exception and retain the rollback failure as secondary diagnostic information; add a fault-injected transaction test.

### [OBS] DBC-008 — DatabaseFake conversion and cancellation do not fully match the real executor

- Evidence status: CONFIRMED BY SOURCE.
- Evidence: `DatabaseFake.Convert<T>` uses `Convert.ChangeType`, whereas production reads use `ValueConverter.Convert<T>` (which handles Guid, DateOnly, TimeOnly, enums and provider-specific values). The fake's async stream yields a pre-materialized list without checking cancellation between items, and `FakeTransaction.CommitAsync/RollBackAsync` ignore their cancellation tokens.
- User impact: tests using the fake can fail to model real scalar conversions and cancellation behavior, allowing application tests to pass under semantics that differ from the real provider path.
- Recommendation: reuse the production value converter for canned scalar results and honor cancellation during fake streaming and transaction completion. Add Guid/DateOnly/enum conversion and mid-stream/commit/rollback cancellation tests.

## Existing guarantees and coverage

- PDR-022 A3 identifier grammar and hostile-input coverage are strong; all four dialects are exercised by pure compilation tests.
- Parameter-limit tests cover just-below/at/above limits for SELECT and all relevant insert paths. `InsertGetId_enforces_the_parameter_limit_on_expanded_Raw_values` now covers the generated-key path after Raw expansion, at the limit and limit+1, on all four dialects.
- Transaction tests cover commit, rollback, nested savepoints, deadlock retries, ambient injected-database participation, detached ExecutionContext retention, and provider/lease disposal failures through deterministic fault injection.
- Query tests cover JSON read/search and JSON-path writes. JSON-null compile coverage now includes SQLite, MySQL and PostgreSQL, SQL Server's explicit unsupported behavior, and real SQLite execution that preserves the containing document.
- Fake tests cover pre-cancelled operations and simple numeric scalar conversion; they do not cover conversion parity for Guid/DateOnly/enums or cancellation after stream enumeration begins.
- No provider-specific driver implementation was changed or re-reviewed in this package report.

## Test assessment for the initial review (2026-11-08)

- Reviewed: `TransactionTests`, `ServerTransactionTests`, `ContractTests`, `IdentifierSafetyTests`, `ParameterLimitTests`, `DatabaseFakeTests`, `QueryUpdateTests`, `QueryRawTests`, `QueryReturningTests`, `QueryObserver`, `DeadlockDetector`, PDR-022 and EN documentation.
- Tests run for this review: NONE.
- Build/CI: NOT RUN.
- SQLite execution: NOT RUN.
- MySQL/PostgreSQL/SQL Server services: NOT RUN.
- Mutation testing: NOT RUN.
- Independent review: NOT RUN.

## Owner decision gate

See [OWNER-DECISIONS.md](../OWNER-DECISIONS.md), AD-022. No runtime fix, public API change, dependency change or roadmap-stage change is authorized by this source review.

## Plain-language explanation of the initial findings (historical snapshot)

The following explains the findings without requiring the reader to know the database internals. The source evidence above remains the precise technical record.

- **DBC-001 — Writing JSON null:** A JSON column can contain an object such as `{"name":"Ada"}`. The query builder promises that setting `data->name` to `null` writes the JSON value `null` inside that object. On SQLite, MySQL and PostgreSQL, the code tries to inspect the value before turning it into JSON text. Because the value is actually null, that code throws instead. In simple terms: the user asks to store “no value” inside the JSON document, but the query fails before it reaches the database. We saw this in `Query.UpdateAsync`, the three dialect `JsonSet` methods and `Grammar.JsonText`; we did not run a reproducing test. SQL Server is different: its current implementation treats JSON null as deleting the property, so it deliberately rejects this request.
- **DBC-002 — Generated-ID insert can exceed the database limit:** A normal insert checks how many values will be sent to the database. An insert that also asks for the new row's ID does not perform that final check. A `Raw` expression can contain several values even though it looks like one insert field. So a caller can build a statement with more parameters than the database allows; the database then rejects it later instead of Naravel rejecting it early and clearly. We traced `CompileInsert`, `CompileInsertGetId` and `CompileContext.Add(Raw)`. We did not send an oversized statement to a live database.
- **DBC-003 — Raw SQL parameter names can clash:** Naravel replaces each `?` in direct SQL with names such as `@p0`. If the SQL already contains `@p0`, both places can end up using the same value. For example, `select @p0, ?` can become `select @p0, @p0`; the second value is no longer separate. The query-builder raw methods already block this reserved name, but the direct `IDatabase` methods do not. We traced `DatabaseExecutor.Prepare` and compared it with `Query.CheckRaw`; we did not execute this against a provider.
- **DBC-004 — Work started in the background can outlive its transaction:** A child task captures the ambient transaction context, but after its owner commits, rolls back or disposes, Naravel marks the leased scope ended. Later use through that captured context throws `InvalidOperationException` instead of borrowing the completed transaction. Work intended to participate must still be awaited inside the callback. PR #328's deterministic regression tests passed on main in CI run `46415126843`.
- **DBC-005 — A cleanup error can leave a connection checked out:** When a transaction is disposed, Naravel should also return its connection to the connection pool. The current code disposes the database transaction first and the connection lease second. If the first cleanup step throws, the second step is skipped. That can leave a connection unavailable for other work. We traced `DatabaseTransaction.DisposeAsync`; we have not run a fault-injection test that makes transaction disposal throw.
- **DBC-006 — Two names for the same connection are treated as different:** A configured default connection may be called `main`. Inside a transaction, asking for the default connection and asking for `main` should refer to the same database. The current comparison checks the literal names, so it can reject one spelling even though both resolve to the same connection. This is a usability/consistency observation, not a demonstrated data corruption issue. We traced the name comparison in `DatabaseService.Connection`; no runtime test was run.
- **DBC-007 — A rollback error can hide the original SQL error:** Suppose a multi-statement operation fails because one SQL statement is invalid. Naravel then tries to roll the transaction back. If rollback also fails, the rollback error can replace the original SQL error. The person debugging the incident may see only the cleanup failure and lose the reason the operation first failed. We traced the catch/rollback path in `DatabaseExecutor.NonQueryManyAsync`; fault injection has not been run.
- **DBC-008 — The test fake can behave differently from a real database:** The fake database used in unit tests converts returned values using simpler rules than the real database code. It also does not always notice cancellation after a stream has started. A test can therefore pass with the fake even though the real provider behaves differently for values such as GUIDs, dates or enums, or when a caller cancels midway. We compared `DatabaseFake.Convert<T>` and its async stream/transaction methods with `ValueConverter.Convert<T>` and the real executor. The suggested parity tests have not been run.

**Verification reminder:** these are source-review findings, not claims that the suggested regression tests have passed. No Database runtime code was changed in this audit.
