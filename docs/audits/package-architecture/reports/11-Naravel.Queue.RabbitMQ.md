# Review Report — Naravel.Queue.RabbitMQ

## Current disposition — 2026-11-30

RQM-001 is VERIFIED CLOSED by the publish-confirm-before-ack implementation (`ReplaceDeliveryAsync`, commit `ab5b896`), included in PR #322 (merge commit `b121f50119e271d4649a03d3dc0b91531cd8b1b5`). Main CI [run #45021484416](https://github.com/km-arc/Naravel/actions/runs/45021484416) ran on that exact `main` merge commit and succeeded. Its `provider-test-and-coverage` artifact records all seven `RabbitMqPublishBeforeAckTests` as passed; the Cache artifact also records the Memcached provider tests as run, not skipped. The exact run commit, every job result, and provider-suite outcomes are recorded below. RQM-002 remains OPEN: `SizeAsync` still reports only the ready queue and omits the delay queue. The remainder of this report records the original 2026-11-09 review and its then-current evidence.

### Main CI at the fix merge — run #45021484416

PR #322 merged to `main` on 2026-11-22 as `b121f50119e271d4649a03d3dc0b91531cd8b1b5`; the fix commit `ab5b896` is an ancestor of that merge. Run #45021484416 was a `main` push on the exact merge commit and concluded successfully.

| CI job | Result |
|---|---|
| Build and test (windows-latest) | success |
| Detect database changes | success |
| Build and test (macos-latest) | success |
| Build and test (ubuntu-latest) | success |
| Service image pins | success |
| Provider integration tests | success |
| Template smoke (the default application and the matrix) | success |
| Database (mysql) | success |
| Database (postgres) | success |
| Database (sqlserver) | success |
| ci-ok | success |
| Publish to NuGet | skipped (non-tag run) |

The provider artifact records 76 Queue tests passed and 113 Cache tests passed, with no failures or skips. All seven `RabbitMqPublishBeforeAckTests` passed. Memcached provider tests also ran and passed in the Cache suite; they were not skipped. The RabbitMQ tests are the evidence for RQM-001; the Memcached outcomes are reported here only because both provider suites were requested in the evidence audit.

## Review metadata

- Package ID: `Naravel.Queue.RabbitMQ`.
- Source project: `src/Naravel.Queue.RabbitMQ/Naravel.Queue.RabbitMQ.csproj`.
- Source-review baseline: `main` at `198b36f9e2753ccfb68354a02480cdc25e7eabc7`; this audit branch contains that commit.
- Review date: 2026-11-09.
- Reviewer mode: principal-architect source and contract review; independent second review NOT RUN.
- Status: REVIEWED WITH FINDINGS (RQM-001 VERIFIED CLOSED; RQM-002 OPEN).
- Files inspected: `RabbitMqQueueDriver.cs`, provider project file, `IQueueDriver`, shared queue contract in `tests/Naravel.Queue.Tests/DriverTests.cs`, `RabbitMqQueueTypeTests`, RabbitMQ section in `docs/en/queue.md` and NuGet README..
- Dependencies: `Naravel.Queue` and `RabbitMQ.Client`; optional provider package..
- Verification performed: source-to-contract tracing and inspection of the listed tests and documentation.
- Verification NOT RUN in the original review: .NET restore/build/test, live provider or service execution unless explicitly stated below, full CI and mutation testing.

## Executive assessment

The provider stores ready jobs, delayed jobs and failed jobs in separate durable queues. It keeps one channel for each in-flight delivery. It supports classic and quorum ready queues. Delays use per-message expiry and dead-lettering; the guide warns that a long-delay message can hold back shorter delays. The publish-before-ack loss risk is verified closed; the reported queue size still ignores delayed jobs.

## Package and dependency map

- Contract: `IQueueDriver`; implementation: `RabbitMqQueueDriver`.
- Registration: `AddRabbitMqDriver`.
- Topology: `netqueue.ready.*`, `netqueue.delay.*`, `netqueue.failed.*` and `netqueue.direct`.
- Ownership: one shared RabbitMQ connection plus one channel per active delivery; the driver implements `IAsyncDisposable`.

## Findings


### [P1] RQM-001 — Retry could lose the message between acknowledgement and republish (VERIFIED CLOSED)

- Remediation state: VERIFIED CLOSED by the publish-confirm-before-ack implementation in `ReplaceDeliveryAsync` (commit `ab5b896`).
- Evidence status: CONFIRMED BY SOURCE, BROKER-BACKED REGRESSION TESTS, AND GREEN PROVIDER CI.
- Exact source evidence: `ReplaceDeliveryAsync` publishes the retry or failed copy and waits for the confirmed publish to finish before calling `AcknowledgeAsync` on the original delivery. If publishing fails, it restores the original delivery entry and rethrows, leaving the original unacknowledged for broker redelivery.
- CI evidence: main run [#45021484416](https://github.com/km-arc/Naravel/actions/runs/45021484416) completed successfully on PR #322's exact merge commit `b121f50119e271d4649a03d3dc0b91531cd8b1b5`; its Provider integration tests job succeeded. The `provider-test-and-coverage` artifact's `Queue/QueueProviders.trx` records these broker-backed tests as passed:
  - `Release_has_the_retry_copy_on_the_broker_before_it_acknowledges_the_original`
  - `Release_that_stops_before_the_copy_is_published_leaves_the_original_deliverable`
  - `Release_that_stops_after_the_copy_is_confirmed_and_before_the_acknowledgement_loses_nothing`
  - `Release_does_not_acknowledge_the_replacement_that_a_worker_popped_in_the_meantime`
  - `Fail_has_the_failed_copy_on_the_broker_and_acknowledges_the_original_after_it`
  - `Fail_that_stops_before_the_copy_is_published_leaves_the_original_deliverable`
  - `Fail_that_stops_after_the_copy_is_confirmed_and_before_the_acknowledgement_loses_nothing`
- Affected API/configuration: `IQueueDriver.ReleaseAsync` and `IQueueDriver.FailAsync`.
- Historical user impact before the fix: A failed job could disappear if the process stopped after RabbitMQ accepted the acknowledgement but before it stored the replacement.
- Historical trigger before the fix: The worker retried a failed job; the broker acknowledged removal of the old message; the application stopped before the new copy was published.
- Historical basis for the finding: The old implementation awaited two separate broker operations in acknowledgement-then-publish order.
- Original test gap: `RabbitMqQueueProviderTests.Shared_contract` checked a successful full call but did not interrupt the process between the acknowledgement and publish. The broker-backed tests listed above now cover those windows for retry and failed-job transfers.
- Verified safe outcome: RabbitMQ confirms the retry or failed copy before the original is acknowledged. A stop in that interval may create a duplicate, but does not lose the only copy.
- Regression tests: implemented in `RabbitMqPublishBeforeAckTests`; CI evidence is linked above.
- Owner decision: the publish-first, acknowledge-after-confirmation ordering is recorded in `CHANGELOG.md`; no runtime change was made during this audit reconciliation.

#### Plain-language explanation

**In everyday words:** The original implementation acknowledged the old message before confirming the replacement. RQM-001 is now closed by publishing and confirming the replacement first.

**Historical example:** A job failed, the old message was acknowledged, and the process stopped before the retry was stored. That ordering could lose the only copy.

**What we checked:** Current `ReplaceDeliveryAsync` publishes and confirms the replacement before acknowledging the original. The broker-backed tests listed above exercise retry and failed-job transfers.

**What remains unproven:** The tests simulate stop windows using driver test seams and closing the delivery channel; they do not kill an operating-system process. Provider CI did run the broker-backed cases.

**How the fix is verified:** `RabbitMqPublishBeforeAckTests` exercises the pre-publish and post-confirmation windows for both retry and failed transfers, plus the case where a worker pops the replacement before the original is acknowledged. The CI artifact records each case as passed.


### [P2] RQM-002 — SizeAsync ignores jobs waiting in the delay queue

- Remediation state: OPEN.
- Evidence status: CONFIRMED BY SOURCE; runtime reproduction NOT RUN.
- Exact source evidence: `IQueueDriver.SizeAsync` describes pending count as ready plus delayed; `RabbitMqQueueDriver.SizeAsync` reads only `netqueue.ready.{queue}` and never reads `netqueue.delay.{queue}`.
- Affected API/configuration: `RabbitMqQueueDriver.SizeAsync`.
- User impact: Dashboards or controls can report an empty or smaller queue while delayed jobs are still waiting.
- Trigger/example: One ready job and one five-minute delayed job exist. The current method reports one, not two.
- Why this proves the concern: The delayed messages are stored in a separate queue in the provider's own topology, and the size method does not query it.
- Existing test gap: The shared contract tests size for an immediate message and after acknowledgement, but not while a delayed message exists.
- Required safe outcome: Include the delay queue count in the approximate pending size, or obtain owner approval to narrow the shared interface contract.
- Regression tests required: Check size with one ready plus one delayed job, after acknowledging ready, after delay expiry and after delivery.
- Owner decision: Not required to record this finding; required before changing runtime behavior.

#### Plain-language explanation

**In everyday words:** The size method looks only at jobs that can run now. It ignores jobs RabbitMQ is holding until their delay ends.

**A realistic example:** If one job is ready and one is scheduled for later, size reports one even though two jobs are pending.

**What we checked:** `IQueueDriver.SizeAsync` describes pending count as ready plus delayed; `RabbitMqQueueDriver.SizeAsync` reads only `netqueue.ready.{queue}` and never reads `netqueue.delay.{queue}`.

**Why that proves the concern:** The delayed messages are stored in a separate queue in the provider's own topology, and the size method does not query it.

**What is not yet proven:** the review inspected source and existing test code only. The behavior was not reproduced by running a test or a live service in this review.

**What should change:** Include the delay queue count in the approximate pending size, or obtain owner approval to narrow the shared interface contract.

**How we will prove the fix:** Check size with one ready plus one delayed job, after acknowledging ready, after delay expiry and after delivery.


## Test assessment

- Existing tests inspected: `QueueDriverContractTests` (found in `tests/Naravel.Queue.Tests/DriverTests.cs`), `RabbitMqQueueTypeTests`, and `RabbitMqQueueProviderTests.Shared_contract` in `tests/Naravel.Queue.Providers.Tests/QueueProviderContractTests.cs`..
- Coverage seen in source: normal acknowledgement, release, failure, queue isolation, priority, concurrent consumers, queue declaration arguments, classic/quorum selection and configuration..
- Gaps in current coverage: no size assertion while a delayed message remains pending; stop windows are simulated by test seams and channel closure rather than killing an operating-system process.
- Tests actually run in the original review: NONE. The later broker-backed CI evidence is recorded in the current disposition above.
- Build/restore in the original review: NOT RUN.
- External service/provider integration in the original review: NOT RUN.
- Mutation testing: NOT RUN.
- Independent review: NOT RUN.

## Documentation and packaging assessment

The guide describes delayed-message head-of-line behavior and distinguishes worker retries from crash redelivery. The current source and broker-backed tests confirm publish-before-ack for retry and failed-job transfers. The original source review did not build a package archive.

## Risk summary and next action

- P1: RQM-001 VERIFIED CLOSED.
- P2: RQM-002.
- P3 / OBS / DOC: none recorded.

Recommended next task: resolve RQM-002 by aligning `SizeAsync` with the shared pending-count contract or obtaining owner approval to narrow that contract. Do not change runtime code in this audit without owner approval.

## Plain-language explanation

This package connects queue jobs to RabbitMQ. It uses separate broker queues for ready, delayed and failed jobs. The source and tests were inspected, but no build, automated test or live broker check was run in this review.
