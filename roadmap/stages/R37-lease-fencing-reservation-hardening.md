# R37 — Lease, fencing and reservation hardening

Parity section: `R37` in [../PARITY-MATRIX.md](../PARITY-MATRIX.md).
Gate: none
Read: `docs/audits/package-architecture/ARCHITECTURE-VETOES.md`, `docs/audits/package-architecture/FINDINGS.md`, the cache and queue source named in Touch, and `docs/en/cache.md`
Touch: `src/Naravel.Cache/**`, `src/Naravel.Cache.Redis/**`, `src/Naravel.Cache.Memcached/**`, `src/Naravel.Queue/**`, `src/Naravel.Queue.Memory/**`, `src/Naravel.Queue.File/**`, `src/Naravel.Queue.Database/**`, `src/Naravel.Queue.Redis/**`, `src/Naravel.Queue.Coordination/**`, their test projects, English docs and audit/roadmap records.
Out of scope: Persian documentation, broker implementation replacement, public release/tag/publish, and unrelated roadmap stages.
Decisions: D1-D11; existing AV-002/AV-003/AV-012/AV-013 remain under their own definitions.

## Tasks
- [x] **R37.T01 — Fencing capability and Redis atomic scripts (AV-002):** expose the guarantee and compatibility property, keep Redis acquire/renew/release owner-checked in Lua, and document Redis failover limitation. **Accept:** focused Cache tests pass and env-gated Redis tests assert persistent/rollback behavior.
- [x] **R37.T02 — Deterministic lease lifecycle (AV-020):** add fake-clock/barrier coverage for renewal, loss, disposal, cancellation and contention. **Accept:** no sleep makes test correctness and the named Cache lease tests pass.
- [x] **R37.T03 — Atomic reservation and reclaim (AV-021):** preserve stale-work fencing for Memory/File/Database/Redis and add fake-clock/barrier reclaim coverage. **Accept:** two workers yield one winner, reclaim increments attempts once, and stale terminal operations return false/no-op.
- [x] **R37.T04 — SQLite and injected clocks (AV-022):** store SQLite expiry in UTC ticks and compare it with the injected clock. **Accept:** provider tests pass and no DateTimeOffset expiry comparison is used for reclaim.
- [x] **R37.T05 — Memcached and broker capabilities (AV-023/AV-024):** keep Memcached unsupported and record RabbitMQ/Kafka as broker-owned redelivery. **Accept:** no lock/unique/reservation fallback uses Memcached and the English veto record says Kafka/RabbitMQ are not applicable.
- [x] **R37.T06 — Audit and documentation closure:** update the existing AV-003 and AV-012 evidence without changing their status, add AV-020 through AV-024, add capability changes and update English roadmap/progress docs. **Accept:** `roadmap/check.py`, documentation checks and Release build/tests pass or failures are explicitly reported.

## Exit evidence
Cache/lock/queue/provider suites pass locally where services are available; live Redis/Memcached suites stay env-gated. Existing AV-003 and AV-012 remain proof-open unless an individual test cites a status-changing closure. No Persian file is changed.
