# AD-004 (proposed): how to close MCD-007, the Memcached lock release race

Status: PROPOSED. Not decided. The owner has not chosen an option, and this file
must not be read as a decision. Closing MCD-007 and AV-002 needs the owner's choice,
the follow-up change, and a green CI run of main at the merge, as for AD-002 and AD-003.

## Problem

`MemcachedLock` cannot be released with an owner check that is atomic. If a holder's
lease expires and another holder acquires the same key before the first holder
releases, the first holder's release can delete the second holder's lock.
(PR #330 records the related fact that the Memcached touch command carries no owner
check, so `MemcachedLock` implements neither `IRefreshableCacheLock` nor
`IForceReleasableCacheLock`.)

What is already true after AD-002 steps 1 to 4b:

- `CacheRateLimiter` takes no lock (one atomic `IncrementAsync` per attempt).
- `MemoryLock` and `RedisLock` implement refresh and force release.
- `CacheLockLease` renews automatically, has a mandatory maximum hold time, and a
  lost-lease token.
- Queue `WithoutOverlapping` and the scheduler overlap lock hold a renewed lease.
  A driver that cannot refresh a lease (Memcached) keeps one fixed lease of the
  configured overlap time, as before.

So the race is confined to Memcached, and the correctness-grade path is Redis.

## Options

### A. Accept the risk, document it, pin it with a test (proposed)

- Document in `docs/en/cache.md` that a Memcached lock is best-effort mutual
  exclusion: it expires on its TTL, a release after expiry can remove another
  holder's lock, and it must not guard a resource that needs correctness-grade
  exclusion. Name Redis as the correctness-grade driver.
- Add a test that pins the behaviour, the way CCH-009 was handled (accepted risk,
  documented, pinned by a test).
- Keep the fixed-lease fallback of steps 4a and 4b.
- Cost: the race remains for users who run locks on Memcached.

### B. Owner-checked release with CAS

- If the Memcached client in use exposes `gets`/`cas`, make release and refresh
  conditional on the value the holder wrote.
- Cost: this narrows the window but does not remove it; it depends on client
  behaviour; and it needs a server test in the provider job. Not verified here
  whether the client exposes CAS.

### C. Refuse locks on Memcached

- `MemcachedLock` throws `NotSupportedException`, as scopes and the raw flush
  already do (MCD-006).
- Cost: a behaviour break for anyone using Memcached locks today. It must be listed
  in CHANGELOG.md as a breaking change to a released package.

## Proposal

Option A. Reason: AD-003 and MCD-006 already set the project's approach for Memcached
limits (state the limit, fail loudly where the operation is dangerous, pin the rest
with a test), and AD-002 already moved correctness-grade locking to the Redis lease
handle. Option C is acceptable if the owner prefers no silent weakness.

## If the owner accepts option A, the follow-up change contains

1. `docs/en/cache.md` (and the matching NuGet README if the lock is described there):
   the best-effort statement above.
2. A test in the Memcached test project that pins the release-after-expiry behaviour.
3. `FINDINGS.md`, `REGISTER.md` and the Memcached report: MCD-007 set to ACCEPTED
   RISK with the decision date.
4. `ARCHITECTURE-VETOES.md`: AV-002 status updated. Whether AV-002 can close also
   depends on step 5 (see below); the owner decides.
5. `roadmap/AUDIT.md`: the closed row, with what was not covered.

## Related open point: AD-002 step 5 (fencing token)

Step 5 is optional in the AD-002 plan. PR #323 already records the limit that a
lease lock cannot stop a stale holder without a token that the resource checks.
Proposal for the owner: defer step 5 past the next release and state the limit in the
cache guide. This is a proposal, not a decision.
