# R39 — NuGet package pages v2

Parity section: `R39` in [../PARITY-MATRIX.md](../PARITY-MATRIX.md).
Gate: - (none)
Read: `AGENTS.md`, `ROADMAP.md`, `roadmap/STAGE-TEMPLATE.md`, `CONTRIBUTING.md` (NuGet page layout), the package pages for the active wave, each matching package's source and project metadata, and the matching test project's `DocsExampleTests.cs` and directly relevant tests.
Touch: `docs/nuget/*.md`, the `DocsExampleTests.cs` files of the matching test projects, `tests/*/*.csproj (only a <Compile Include> of tests/Shared/DocSnippets.cs)`, and `CHANGELOG.md` (edited once for the single `[Unreleased]` entry).
Out of scope: source/runtime changes, API or configuration changes, package/version changes, tagging, publishing, and later waves before the current wave's PR is merged.
Decisions: use the page standard and wave order below exactly; verify every claim against source and tests.
Owner-approved scope extensions (2026-12-16): the 500-line default does not apply to R39 waves, and matching `tests/*/*.csproj` files may receive only a `<Compile Include>` linking `tests/Shared/DocSnippets.cs`. The 20-file limit and all accuracy rules still apply.

## Tasks
- [x] **R39.T01 — Refresh wave 1 package pages:** update the listed pages and matching documentation-example tests. **Accept:** every page meets the page standard below, and every copyable code sample is covered by its matching test.
- [x] **R39.T02 — Refresh the remaining package pages:** after wave 1 is merged, process the remaining packages one wave per pass. **Accept:** each wave is a separate PR of at most 20 files, and no later wave starts before the current PR is merged.
- [x] **R39.T03 — Verify source claims and examples:** check package names, options, defaults, methods, exception messages and limits against package source, metadata and tests. **Accept:** the PR cites the source files used; no unverified API, key, package or behavior is stated.
- [x] **R39.T04 — Validate each wave:** run the required documentation and packed-package checks and report CI results. **Accept:** `check-package-readmes.py` verifies packed packages, `check-doc-names.py --strict` and `roadmap/check.py` pass, and the PR records checks actually run and not run.

## Page standard
- Header with badges and a one-line description.
- Install table: package, needs, providers.
- A complete Quick start: Program.cs plus the JSON configuration and the expected result.
- Three to five task snippets, each titled by the question it answers.
- A configuration table: key, default, valid values.
- A Testing section using the package's fake or in-memory double.
- A Limits and errors section with the exact exception messages and documented limits (non-fencing leases, Memcached counters, Redis Cluster).
- Related packages, and absolute https://github.com/km-arc/Naravel/blob/main/... links only.
- Main packages 80 to 150 lines; provider packages shorter.

Every code sample is verified against source and covered by a test in the package's `DocsExampleTests.cs`, or labelled illustrative with a reason; every key, default, method name and exception message is checked against source with the file cited in the PR; never invent an API, key or package; omit a section that has nothing real to say; one wave per pass and one PR per wave, at most 20 files each.

## Waves
Wave 1: Foundation, Cache, Queue, Routing, Database, Mail, Events, Scheduling, Templates, Encryption. Then the remaining packages.

Each PR runs `check-package-readmes.py` against packed packages, `check-doc-names.py --strict` and `roadmap/check.py`, and shows CI results.

## Exit evidence
Record the files changed, samples added to `DocsExampleTests.cs` and whether they pass, names checked against source, CI results, and anything NOT RUN with the reason in each wave's PR.
