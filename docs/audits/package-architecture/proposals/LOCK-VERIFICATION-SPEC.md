# Lock verification spec: independent review and mutation testing (AD-002 steps 2 to 4b)

Status: PROPOSED. Written from the descriptions of PRs #330, #334, #338 and #340,
not from reading the source. Class and file names are the ones those PRs name; confirm
the paths before running anything.

## Why

The PRs for AD-002 steps 2, 3, 4a and 4b each record that independent review and
mutation testing of the concurrency logic were NOT DONE. This spec defines that work so
the "not done" note can be closed by evidence, or kept honestly if parts stay open.

## Scope

| Area | Code to verify | Behaviour that must be pinned |
| --- | --- | --- |
| Step 1 | `CacheRateLimiter` | one atomic `IncrementAsync` per attempt; no lock taken |
| Step 2 | `MemoryLock`, `RedisLock`, `IRefreshableCacheLock`, `IForceReleasableCacheLock` | refresh sets the lease to ttl from now (does not add); token-checked refresh and release; `ttl <= 0` refused before any call; exactly one winner when release and force release race |
| Step 3 | `CacheLockLease`, `CacheLockLostException` | lease taken for `min(MaxHold, 60 s)`; renewal every third of the lease; lost-lease token fires when renewal fails or `MaxHold` ends; `BlockAsync` and `TryRunAsync` throw without calling the callback when acquiring already used up `MaxHold` |
| Step 4a | queue `WithoutOverlapping` | `ExpireAfter` is the longest hold; lease `min(ExpireAfter, 60 s)`; warning with job id and queue name (never the lock key) on loss; the job is not stopped and does not fail |
| Step 4b | `Scheduler.RunAsync` overlap lock | `OverlapTime` is the longest hold; loss logs an error naming the task and cancels the handler's `CancellationToken`; `OperationCanceledException` after loss, while the host is not stopping, counts as outcome `lost` |
| Fallback | Memcached lock, `SchedulerFake` lock | a lock that cannot refresh keeps one fixed lease of the configured time |

## Part 1: mutation testing

Tool: Stryker.NET. Run it per test project, with a `--mutate` filter for the classes in
the table, so a run stays small enough to finish.

Needs a real Redis. Mutants in `RedisLock` and the renewal path are only killed by tests
that talk to Redis. The in-process proxy tests cannot kill them (PR #330 notes the proxy
does not support `KeyDeleteAsync`). Run this as a manual or nightly workflow with a Redis
service container. Do not put it in the PR gate.

Rules:

1. Every surviving mutant is either killed by a new test, or recorded as equivalent
   with a one-line reason. "Hard to test" is not a reason.
2. Report the mutation score per class, and the list of survivors with their status.
3. Report separately any mutant that was not run (timeout, compile error, excluded
   file). Do not fold them into the score.
4. Suggested starting thresholds (a proposal, tune after the first run): break below
   80%, goal 90% for the classes in the table.

Mutations that must not survive (each needs a test that fails without it):

- renewal interval changed (a third of the lease) or removed;
- `min(MaxHold, 60 s)` changed to `MaxHold` or to a constant;
- token comparison dropped in the refresh or release script;
- `ttl <= 0` guard removed or inverted;
- lost-lease token never fired, or fired when no loss happened;
- callback called after `MaxHold` was already used up;
- `lost` outcome counted when the host is stopping;
- fixed-lease fallback replaced by the renewed path for a driver that cannot refresh.

## Part 2: independent review

Reviewer: someone who is neither the author of the code nor the author of its tests
(a person, or a separate review run with no access to the author's reasoning).

Checklist:

1. Renewal against expiry: can the lease expire between two renewals when a renewal is
   slow or delayed? What is the worst case for a crashed holder (documented as about one
   minute)?
2. Release after loss: is a release of a lock that was lost, or already released,
   harmless (no deletion of another holder's lock)?
3. Double dispose, dispose during renewal, and cancellation during renewal.
4. Exceptions inside the renewal loop: swallowed, logged, or turned into loss?
5. Clock: which clock decides `MaxHold`? Is it monotonic?
6. Redis scripts: owner token checked in every script; `pexpire` units; return values
   handled for `0` and `1`.
7. Adoption: 4a and 4b do not log the lock key; neither stops work by force, and the
   docs say so.
8. The documentation claims in the cache, queue and scheduling guides match the code,
   including what is not guaranteed (no fencing without step 5).

## Part 3: CI precondition (confirmed from PR #342)

PR #339 stated the provider job did not run `Naravel.Queue.Coordination.Tests`, so the
Redis two-worker test was skipped everywhere. PR #341 added that project and
`Naravel.Scheduling.Tests` to the provider job. PR #342 (audit row D-106) records the
result of run 45800424435 on main for both projects, including that nothing was
skipped; read the figures there, they are not copied into this file.

Before the mutation run, check only that the same two steps are still in the workflow
at the commit being mutated, and that the Redis service is available to the mutation
workflow too, because that decides which mutants can be killed.

## Evidence to record when done

In `roadmap/AUDIT.md`, a new row (next free D-number) with:

- the Stryker version and command, the commit it ran on, and the CI run or log;
- the score per class and the survivor list;
- what was not covered (for example Memcached lock behaviour, or any class excluded);
- who reviewed, which checklist items passed, and any finding opened.

Do not close the "NOT DONE" notes of D-102 to D-105 unless both parts have evidence.
