# PDR-028 — Bounded in-process queue coordination state

## Native-first verdict

Use the existing .NET primitives: a process-wide registry guarded by a short synchronous lock, reference-counted entries, per-queue locks or semaphores, and deterministic disposal after the final user leaves. No new package, hosted service, timer, public API, or custom background cleanup loop is justified.

**Status: PROPOSED — awaiting explicit owner approval.** This record proposes a narrow follow-up to PDR-027. It does not authorize runtime changes until approved. It does not change the durable File queue format, the Memory queue's same-name sharing contract, or the public driver APIs.

## Problem and scope

The package-architecture audit identifies an unbounded process-lifetime state problem:

- MEM-001: MemoryQueueDriver keeps static queue lists, lock objects, and a private failed-message dictionary. Empty queue probes create entries, and there is no safe retirement path.
- FILE-002: FileQueueDriver keeps a static dictionary of SemaphoreSlim instances keyed by canonical queue folder. Entries are never removed or disposed.

The relevant source is:
- src/Naravel.Queue.Memory/MemoryQueueDriver.cs
- src/Naravel.Queue.File/FileQueueDriver.cs

The Memory driver intentionally shares a queue between driver instances using the same connection name within one process. The File driver uses a process-wide gate to serialize reserve/reclaim/settle operations for one canonical queue folder. Both guarantees must remain intact while callers are active.

This PDR covers only process-local coordination metadata. It does not change durable queue messages, retry/visibility semantics, queue naming, file layout, cross-process coordination, or failed-job store contracts.

## Decision proposal

### AD-028.1 — Memory queue state lifecycle

Replace the three independent static dictionaries with one process-wide registry keyed by the existing connection-name and queue-name identity. Each entry owns its message list, one synchronization object, and an active-operation reference count.

1. An operation obtains an entry lease while holding the registry lock. The reference is incremented before the registry lock is released.
2. The operation performs its existing state transition under that entry's synchronization object.
3. It releases the entry synchronization object before returning the registry reference.
4. The final reference release, under the registry lock, checks the message list under its entry lock. If the list is empty, it removes that exact entry from the registry.
5. A non-empty queue remains registered even when idle. Reserved and delayed messages therefore cannot disappear merely because no operation is currently running.
6. A later operation for the same connection and queue creates a new empty entry only after the previous entry was proven empty and retired.

The lock order is mandatory: registry lock only for lease acquisition/reference bookkeeping; queue lock only for queue mutation; never wait for the queue lock while holding it and never acquire the registry lock while still holding the queue lock. The final-release path may take the queue lock while holding the registry lock only after the operation has released its queue lock and its reference count reached zero. No operation can then hold or wait on that entry without first acquiring a new reference through the registry.

Remove the private Failed dictionary only after confirming that it has no read/inspection contract and that QueueWorkerService records terminal failures through IFailedJobStore before calling TryFailAsync. IFailedJobStore remains the sole failed-job record. Do not silently drop a public failed-job capability; there is no public read path for this private dictionary.

### AD-028.2 — File queue gate lifecycle

Replace the static SemaphoreSlim dictionary with a process-wide registry of reference-counted gate entries, retaining the current canonical full-path key and OrdinalIgnoreCase comparer.

1. Acquire a reference to the gate entry under the registry lock before awaiting SemaphoreSlim.WaitAsync. This reference includes both the active holder and every waiter.
2. After WaitAsync succeeds, run the existing operation unchanged.
3. In a finally path, release the semaphore if acquired, then release the registry reference.
4. If WaitAsync is cancelled or faults, release the registry reference even though the semaphore was never acquired.
5. Remove and dispose an entry only when its reference count reaches zero. Removal must compare the exact entry instance so an older release cannot remove a newer gate created for the same key.
6. A new caller must acquire its reference under the same registry lock, so it can never race with disposal of an entry it is about to use.

The gate remains process-local. File.Move and the existing filesystem rules continue to arbitrate between separate processes. The canonical key and case-insensitive comparer are preserved to avoid weakening current in-process serialization.

## Alternatives considered

- Remove entries whenever an operation completes: rejected because queued, delayed, or reserved messages still require the same Memory state, and File waiters could be split across two semaphores.
- Remove Memory state when the queue is empty without operation references: rejected because a concurrent caller may already hold the old state while a new caller creates a replacement state.
- Dispose File semaphores when the holder releases: rejected because waiters may still be queued on the semaphore.
- Add a periodic cleanup hosted service or timer: rejected because it adds lifecycle, shutdown, and DI complexity where reference counting provides immediate deterministic retirement.
- Add a public Clear/Dispose API or require callers to dispose drivers: rejected because driver instances are manager-owned and same-name Memory state is shared across instances; a caller must not be able to clear another live user's queue.
- Add a new dependency: rejected; the framework primitives are sufficient.

## Compatibility and operational guarantees

- No public API, constructor, option, configuration key, package dependency, or serialized envelope changes.
- Memory instances with the same connection name continue to share all live messages and reservations in the process. Different connection names remain isolated.
- Memory entries are reclaimed only after the queue is empty and no operation is using or waiting to use the entry.
- File operations for the same canonical root and queue remain serialized within one process, including waiters and cancelled waiters.
- File queue contents and directory layout survive process restart exactly as before. The in-memory gate may be recreated on the next operation.
- No cleanup path may remove a non-empty Memory queue, retire an entry with an active operation/waiter, dispose a semaphore still in use, or create two effective gates for one key.
- The private Memory Failed dictionary is removed only because the public IFailedJobStore is already the supported failed-job record.

## Required regression and stress proof

Memory:
- Repeated empty PopAsync and GetSizesAsync calls across thousands of unique queue names leave no idle registry entries.
- A push followed by pop/reservation keeps the entry alive; release keeps the message; ack or fail drains it and allows reclamation.
- Two driver instances with the same connection name observe the same live message and reservation; different connection names remain isolated.
- Concurrent push/pop/ack/release operations racing final retirement never lose a message, split one queue across two state objects, or permit two simultaneous reservations.
- Terminal failures remain visible through IFailedJobStore; no duplicate private payload collection remains.

File:
- Thousands of unique canonical root/queue pairs leave no idle gate entries after all operations complete.
- Concurrent operations on one root/queue use one effective gate; distinct roots or queues remain independent.
- A cancelled waiter releases its reference and does not strand or dispose the active holder's semaphore.
- Race gate retirement with new callers and queued waiters; prove no ObjectDisposedException, duplicate reservation, lost message, or overlapping reserve/reclaim/settle critical section.
- Existing File provider contract, quarantine, atomic-write, stale-reservation and multi-process file-move tests remain unchanged and pass.

Verification:
- Run focused Memory and File tests, the complete Queue test project, Release solution build/test, roadmap/check.py and git diff --check.
- Run the existing Windows, macOS, Ubuntu, Provider Integration and CI gates.
- Run mutation testing on the registry reference-count/retirement conditions where supported.
- Request an independent review because this is concurrency-sensitive.
- Record heap/soak evidence for high-cardinality queue names; a source-level entry-count test alone is not a substitute for the stress run.

## Explicit non-goals

Do not change QueueManager/driver-manager lifetime, introduce driver disposal semantics, alter queue connection identity, change File queue path/case behavior, add automatic failed-job retention, or address unrelated findings such as QUE-003, PGE-001, AV-002, or other open architecture vetoes.

## Approval

Owner approval is required before implementation. Once approved, implementation is tracked as R36.5 in ROADMAP.md and its stage file. This proposal PR contains no runtime code and does not mark MEM-001, FILE-002, or AV-010 closed.
