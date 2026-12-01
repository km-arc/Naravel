# Package Review Register

Current synchronization baseline: `main` at `198b36f9e2753ccfb68354a02480cdc25e7eabc7` (this audit branch is 0 commits behind `main`). The audit branch contains additional review commits; `main` was not changed by the audit. Each report keeps its original source-review baseline and notes any newer source revalidation.

Inventory: **36** packable source projects. There are 35 package pages in `docs/nuget/`; `Naravel.Foundation` uses `docs/en/foundation.md` as its packed README.

| Order | Package ID | Source project | Package README | Status | Findings |
|---:|---|---|---|---|---|
| 01 | `Naravel.Foundation` | `src/Naravel.Foundation/Naravel.Foundation.csproj` | `docs/en/foundation.md` | REVIEWED WITH FINDINGS | [Report](reports/01-Naravel.Foundation.md): 2 P2 VERIFIED CLOSED, 2 P2 ACCEPTED RISK (owner decisions D-83, D-84) |
| 02 | `Naravel.Cache` | `src/Naravel.Cache/Naravel.Cache.csproj` | `docs/nuget/Naravel.Cache.md` | REVIEWED WITH FINDINGS | [Report](reports/02-Naravel.Cache.md): 2 P1 VERIFIED CLOSED (PR #299, PR #324), 4 P2 OPEN, 1 P3 OPEN, 1 P3 ACCEPTED RISK, 1 DOC |
| 03 | `Naravel.Redis` | `src/Naravel.Redis/Naravel.Redis.csproj` | `docs/nuget/Naravel.Redis.md` | REVIEWED WITH FINDINGS | [Report](reports/03-Naravel.Redis.md): 2 P2, 1 OBS |
| 04 | `Naravel.Cache.Redis` | `src/Naravel.Cache.Redis/Naravel.Cache.Redis.csproj` | `docs/nuget/Naravel.Cache.Redis.md` | REVIEWED WITH FINDINGS | [Report](reports/04-Naravel.Cache.Redis.md): 1 P2 VERIFIED CLOSED (PR #298), 2 P2 OPEN |
| 05 | `Naravel.Cache.Memcached` | `src/Naravel.Cache.Memcached/Naravel.Cache.Memcached.csproj` | `docs/nuget/Naravel.Cache.Memcached.md` | REVIEWED WITH FINDINGS | [Report](reports/05-Naravel.Cache.Memcached.md): 2 P1 VERIFIED CLOSED (PR #305 and MCD-007 by removal in PR #343; CI run #45874555721), 7 P2 OPEN, 1 P3 OPEN, 1 OBS VERIFIED CLOSED (PR #319; AD-001 DECIDED) |
| 06 | `Naravel.Queue` | `src/Naravel.Queue/Naravel.Queue.csproj` | `docs/nuget/Naravel.Queue.md` | REVIEWED WITH FINDINGS | [Report](reports/06-Naravel.Queue.md): 1 P2, 4 OBS |
| 07 | `Naravel.Queue.Memory` | `src/Naravel.Queue.Memory/Naravel.Queue.Memory.csproj` | `docs/nuget/Naravel.Queue.Memory.md` | REVIEWED WITH FINDINGS | [Report](reports/07-Naravel.Queue.Memory.md): 2 P2, 1 DOC |
| 08 | `Naravel.Queue.File` | `src/Naravel.Queue.File/Naravel.Queue.File.csproj` | `docs/nuget/Naravel.Queue.File.md` | REVIEWED WITH FINDINGS | [Report](reports/08-Naravel.Queue.File.md): 1 P1 VERIFIED CLOSED (PR #293), 3 P2 VERIFIED CLOSED (FILE-007 by PR #308 with the letter-case limit ACCEPTED RISK; FILE-004 and FILE-006 by PR #311), 3 P2 OPEN |
| 09 | `Naravel.Queue.Database` | `src/Naravel.Queue.Database/Naravel.Queue.Database.csproj` | `docs/nuget/Naravel.Queue.Database.md` | REVIEWED WITH FINDINGS | [Report](reports/09-Naravel.Queue.Database.md): 3 P2 (DBQ-001 VERIFIED CLOSED by PR #313), 1 DOC, 1 OBS |
| 10 | `Naravel.Queue.Redis` | `src/Naravel.Queue.Redis/Naravel.Queue.Redis.csproj` | `docs/nuget/Naravel.Queue.Redis.md` | REVIEWED WITH FINDINGS | [Report](reports/10-Naravel.Queue.Redis.md): 3 P2 (RQR-001 VERIFIED CLOSED by PR #313; RQR-002 OPEN, partly fixed by PR #316), 3 OBS, 1 DOC |
| 11 | `Naravel.Queue.RabbitMQ` | `src/Naravel.Queue.RabbitMQ/Naravel.Queue.RabbitMQ.csproj` | `docs/nuget/Naravel.Queue.RabbitMQ.md` | REVIEWED WITH FINDINGS | [Report](reports/11-Naravel.Queue.RabbitMQ.md): RQM-001 P1 VERIFIED CLOSED (commit `ab5b896`, PR #322 merge `b121f50119e271d4649a03d3dc0b91531cd8b1b5`; main CI run #45021484416 on that merge), RQM-002 P2 OPEN |
| 12 | `Naravel.Queue.Kafka` | `src/Naravel.Queue.Kafka/Naravel.Queue.Kafka.csproj` | `docs/nuget/Naravel.Queue.Kafka.md` | REVIEWED WITH FINDINGS | [Report](reports/12-Naravel.Queue.Kafka.md): KFK-001 P2 OPEN |
| 13 | `Naravel.Queue.Coordination` | `src/Naravel.Queue.Coordination/Naravel.Queue.Coordination.csproj` | `docs/nuget/Naravel.Queue.Coordination.md` | REVIEWED WITH FINDINGS | [Report](reports/13-Naravel.Queue.Coordination.md): 1 P2 OPEN — OWNER DECISION |
| 14 | `Naravel.Queue.Encryption` | `src/Naravel.Queue.Encryption/Naravel.Queue.Encryption.csproj` | `docs/nuget/Naravel.Queue.Encryption.md` | REVIEWED WITH OBSERVATION | [Report](reports/14-Naravel.Queue.Encryption.md): 1 OBS — TEST COVERAGE |
| 15 | `Naravel.Events` | `src/Naravel.Events/Naravel.Events.csproj` | `docs/nuget/Naravel.Events.md` | REVIEWED — NO SOURCE-LEVEL FINDINGS | [Report](reports/15-Naravel.Events.md) |
| 16 | `Naravel.Events.Queue` | `src/Naravel.Events.Queue/Naravel.Events.Queue.csproj` | `docs/nuget/Naravel.Events.Queue.md` | REVIEWED — NO SOURCE-LEVEL FINDINGS | [Report](reports/16-Naravel.Events.Queue.md) |
| 17 | `Naravel.Database` | `src/Naravel.Database/Naravel.Database.csproj` | `docs/nuget/Naravel.Database.md` | REVIEWED WITH FINDINGS | [Report](reports/17-Naravel.Database.md): 5 P2 OPEN, 3 OBS |
| 18 | `Naravel.Database.Sqlite` | `src/Naravel.Database.Sqlite/Naravel.Database.Sqlite.csproj` | `docs/nuget/Naravel.Database.Sqlite.md` | REVIEWED WITH FINDINGS | [Report](reports/18-Naravel.Database.Sqlite.md): 1 P2, 1 DOC |
| 19 | `Naravel.Database.MySql` | `src/Naravel.Database.MySql/Naravel.Database.MySql.csproj` | `docs/nuget/Naravel.Database.MySql.md` | REVIEWED — NO SOURCE-LEVEL FINDINGS | [Report](reports/19-Naravel.Database.MySql.md) |
| 20 | `Naravel.Database.Postgres` | `src/Naravel.Database.Postgres/Naravel.Database.Postgres.csproj` | `docs/nuget/Naravel.Database.Postgres.md` | REVIEWED — NO SOURCE-LEVEL FINDINGS | [Report](reports/20-Naravel.Database.Postgres.md) |
| 21 | `Naravel.Database.SqlServer` | `src/Naravel.Database.SqlServer/Naravel.Database.SqlServer.csproj` | `docs/nuget/Naravel.Database.SqlServer.md` | REVIEWED — NO SOURCE-LEVEL FINDINGS | [Report](reports/21-Naravel.Database.SqlServer.md) |
| 22 | `Naravel.Database.EntityFrameworkCore` | `src/Naravel.Database.EntityFrameworkCore/Naravel.Database.EntityFrameworkCore.csproj` | `docs/nuget/Naravel.Database.EntityFrameworkCore.md` | REVIEWED WITH OBSERVATION | [Report](reports/22-Naravel.Database.EntityFrameworkCore.md): 1 OBS |
| 23 | `Naravel.Pagination` | `src/Naravel.Pagination/Naravel.Pagination.csproj` | `docs/nuget/Naravel.Pagination.md` | REVIEWED WITH OBSERVATION | [Report](reports/23-Naravel.Pagination.md): PGN-001 OBS OPEN |
| 24 | `Naravel.Pagination.EntityFrameworkCore` | `src/Naravel.Pagination.EntityFrameworkCore/Naravel.Pagination.EntityFrameworkCore.csproj` | `docs/nuget/Naravel.Pagination.EntityFrameworkCore.md` | REVIEWED WITH FINDINGS | [Report](reports/24-Naravel.Pagination.EntityFrameworkCore.md): PGE-001 P2 OPEN |
| 25 | `Naravel.Encryption` | `src/Naravel.Encryption/Naravel.Encryption.csproj` | `docs/nuget/Naravel.Encryption.md` | REVIEWED — NO SOURCE-LEVEL FINDINGS | [Report](reports/25-Naravel.Encryption.md) |
| 26 | `Naravel.Filesystem` | `src/Naravel.Filesystem/Naravel.Filesystem.csproj` | `docs/nuget/Naravel.Filesystem.md` | REVIEWED WITH FINDINGS | [Report](reports/26-Naravel.Filesystem.md): FSS-001 P2 OPEN |
| 27 | `Naravel.Mail` | `src/Naravel.Mail/Naravel.Mail.csproj` | `docs/nuget/Naravel.Mail.md` | REVIEWED — NO SOURCE-LEVEL FINDINGS | [Report](reports/27-Naravel.Mail.md) |
| 28 | `Naravel.Mail.Smtp` | `src/Naravel.Mail.Smtp/Naravel.Mail.Smtp.csproj` | `docs/nuget/Naravel.Mail.Smtp.md` | REVIEWED — NO SOURCE-LEVEL FINDINGS | [Report](reports/28-Naravel.Mail.Smtp.md) |
| 29 | `Naravel.Mail.Queue` | `src/Naravel.Mail.Queue/Naravel.Mail.Queue.csproj` | `docs/nuget/Naravel.Mail.Queue.md` | REVIEWED — NO SOURCE-LEVEL FINDINGS | [Report](reports/29-Naravel.Mail.Queue.md) |
| 30 | `Naravel.Notifications` | `src/Naravel.Notifications/Naravel.Notifications.csproj` | `docs/nuget/Naravel.Notifications.md` | REVIEWED — NO SOURCE-LEVEL FINDINGS | [Report](reports/30-Naravel.Notifications.md) |
| 31 | `Naravel.Notifications.Mail` | `src/Naravel.Notifications.Mail/Naravel.Notifications.Mail.csproj` | `docs/nuget/Naravel.Notifications.Mail.md` | REVIEWED — NO SOURCE-LEVEL FINDINGS | [Report](reports/31-Naravel.Notifications.Mail.md) |
| 32 | `Naravel.Notifications.Queue` | `src/Naravel.Notifications.Queue/Naravel.Notifications.Queue.csproj` | `docs/nuget/Naravel.Notifications.Queue.md` | REVIEWED — NO SOURCE-LEVEL FINDINGS | [Report](reports/32-Naravel.Notifications.Queue.md) |
| 33 | `Naravel.Broadcasting` | `src/Naravel.Broadcasting/Naravel.Broadcasting.csproj` | `docs/nuget/Naravel.Broadcasting.md` | REVIEWED WITH FINDINGS | [Report](reports/33-Naravel.Broadcasting.md): BRD-001 P2 OPEN, BRD-002 P2 OPEN |
| 34 | `Naravel.Routing` | `src/Naravel.Routing/Naravel.Routing.csproj` | `docs/nuget/Naravel.Routing.md` | REVIEWED WITH FINDINGS | [Report](reports/34-Naravel.Routing.md): RTG-001 P2 OPEN |
| 35 | `Naravel.Routing.Cache` | `src/Naravel.Routing.Cache/Naravel.Routing.Cache.csproj` | `docs/nuget/Naravel.Routing.Cache.md` | REVIEWED WITH FINDINGS | [Report](reports/35-Naravel.Routing.Cache.md): RTC-001 P2 OPEN |
| 36 | `Naravel.Scheduling` | `src/Naravel.Scheduling/Naravel.Scheduling.csproj` | `docs/nuget/Naravel.Scheduling.md` | REVIEWED — NO SOURCE-LEVEL FINDINGS | [Report](reports/36-Naravel.Scheduling.md) |

## Inventory verification

- [x] Read the recursive repository tree and identified all projects under `src/**/*.csproj`.
- [x] Read each of the 36 source project files and checked its package ID / default name, explicit `IsPackable` setting, README metadata, project references, and package references.
- [x] Confirmed that none of the 36 source project files sets `IsPackable=false`.
- [x] Counted 35 Markdown package pages in `docs/nuget/`.
- [x] Confirmed that `Naravel.Foundation` packs `docs/en/foundation.md` as `README.md`, which explains the 35-vs-36 documentation-page count.
- [ ] Verify the final generated package count from a real `dotnet pack` archive (NOT RUN in this remote source-inspection pass).

## Finding lifecycle

Individual findings and their remediation states are tracked in [FINDINGS.md](FINDINGS.md). A finding remains OPEN until the owner authorizes remediation. It then moves through APPROVED FOR REMEDIATION, IN REMEDIATION, FIXED — WAITING VERIFICATION, and only becomes VERIFIED CLOSED after the exact regression tests and required CI checks pass. ACCEPTED RISK requires an explicit owner decision recorded with rationale. A package can be REVIEWED WITH FINDINGS while its findings remain open.

## Architecture veto gate

Owner decisions that must be settled before remediation is scheduled are recorded in [OWNER-DECISIONS.md](OWNER-DECISIONS.md), including AD-021 for Queue Coordination. These are not pre-approved by the audit.


[ARCHITECTURE-VETOES.md](ARCHITECTURE-VETOES.md) records nineteen mandatory architecture vetoes. They supersede historical PDR acceptance for the target production architecture; they are not accepted risks and remain open until verified remediation.

## Cross-package findings

Cross-package findings are recorded once in [FINDINGS.md](FINDINGS.md), with every affected package linked. Package count and documentation placement are inventory clarifications, not implementation defects.
