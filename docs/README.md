# Documentation

This index is the entry point for Naravel's maintained English documentation. Documentation is kept in one authoritative language so API descriptions, examples, and package guidance can be reviewed against the implementation without translation drift.

## Start here

- [Repository README](../README.md) — project overview and quickstart.
- [Getting started](en/getting-started.md) — creating an app, packages, registration, and first use.
- [Module overview](en/modules.md) — capabilities and package boundaries.
- [Architecture](en/architecture.md) — internal design and dependency rules.
- [Laravel parity](en/laravel-parity.md) — adopted, adapted, and declined Laravel concepts.
- [Alternatives](en/alternatives.md) — when another .NET library fits queue, scheduling or cache better.
- [NuGet package pages](nuget/) — package-specific installation and dependency information.

## Migration guides

- [Migrating from Naravel 0.3.0 to 0.4.0](migration/0.3-to-0.4.md)
- [Migrating from Naravel 0.4.0 to 0.5.0](migration/0.4-to-0.5.md)

## Module guides

All maintained module guides live in [docs/en](en/):

- [Foundation](en/foundation.md)
- [Cache](en/cache.md)
- [Queue](en/queue.md) and [Queue coordination](en/queue-coordination.md)
- [Events](en/events.md)
- [Mail](en/mail.md)
- [Notifications](en/notifications.md)
- [Database](en/database.md) and [Database dialects](en/database-dialects.md)
- [Pagination](en/pagination.md)
- [Filesystem](en/filesystem.md)
- [Routing](en/routing.md)
- [Scheduling](en/scheduling.md)
- [Broadcasting](en/broadcasting.md)
- [Encryption](en/encryption.md)
- [Redis](en/redis.md)
- [Session](en/session.md) and [Authentication](en/auth.md) recipes
- [Password hashing](en/hashing.md)
- [Trimming and Native AOT](en/trimming-aot.md)

## Design decisions

Accepted and declined design decisions are recorded in [docs/pdr/en](pdr/en/). PDRs explain the Laravel concept, the native .NET alternative, the value added, the decision, and rejected alternatives.

## Project status and contribution

- [ROADMAP.md](../ROADMAP.md) is the sole source of truth for stage status and NEXT.
- [CHANGELOG.md](../CHANGELOG.md) records released and unreleased user-visible changes.
- [CONTRIBUTING.md](../CONTRIBUTING.md) explains how to propose and verify changes.
- [AGENTS.md](../AGENTS.md) contains repository-wide engineering and documentation rules.
