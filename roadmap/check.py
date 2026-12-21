#!/usr/bin/env python3
"""Validate roadmap stage files, IDs, dependencies, parity links, and NEXT."""

from __future__ import annotations

import re
import subprocess
import sys
from pathlib import Path, PurePosixPath


ROOT = Path(__file__).resolve().parents[1]
ROADMAP = ROOT / "ROADMAP.md"
MATRIX = ROOT / "roadmap" / "PARITY-MATRIX.md"
STAGES = ROOT / "roadmap" / "stages"
STAGE_ID = r"R\d{2}(?:\.\d+)?"
EXPECTED_IDS = ({f"R{i:02}" for i in range(36)} | {f"R36.{i}" for i in range(1, 5)} | {"R37", "R38", "R39", "R40"})

def fail(errors: list[str]) -> int:
    for error in errors:
        print(f"ERROR: {error}")
    return 1 if errors else 0


def main() -> int:
    errors: list[str] = []
    roadmap = ROADMAP.read_text(encoding="utf-8")
    matrix = MATRIX.read_text(encoding="utf-8")

    try:
        tracked_files = subprocess.run(
            ["git", "ls-files"], cwd=ROOT, check=True, capture_output=True, text=True
        ).stdout.splitlines()
    except (OSError, subprocess.CalledProcessError):
        tracked_files = None
        print("NOTICE: git not available or not a repository; tracked-artifact check skipped")
    if tracked_files is not None:
        generated_files = [
            path
            for path in tracked_files
            if {"bin", "obj", "BenchmarkDotNet.Artifacts", ".vscode"} & set(PurePosixPath(path).parts)
        ]
        if generated_files:
            errors.append(
                f"tracked build artifacts found (bin/, obj/, BenchmarkDotNet.Artifacts/, .vscode/): {generated_files}"
            )

    next_match = re.search(rf"(?m)^NEXT:\s*({STAGE_ID}|none)\s*$", roadmap)
    if not next_match:
        errors.append("ROADMAP.md must contain exactly one NEXT: R## (or none) pointer.")
        next_id = None
        next_is_none = False
    else:
        next_is_none = next_match.group(1) == "none"
        next_id = None if next_is_none else next_match.group(1)
    if len(re.findall(r"(?m)^NEXT:", roadmap)) != 1:
        errors.append("ROADMAP.md must contain one and only one NEXT pointer.")

    rows: dict[str, tuple[set[str], str]] = {}
    for line in roadmap.splitlines():
        if not line.startswith("| R"):
            continue
        cells = [cell.strip() for cell in line.strip().strip("|").split("|")]
        if len(cells) != 5 or not re.fullmatch(STAGE_ID, cells[0]):
            continue
        stage_id, _, dep_text, _, status = cells
        dependencies = set(re.findall(rf"(?<![A-Z0-9.]){STAGE_ID}(?![A-Z0-9.])", dep_text))
        if stage_id in rows:
            errors.append(f"duplicate roadmap table row: {stage_id}")
        rows[stage_id] = (dependencies, status)

    if set(rows) != EXPECTED_IDS:
        errors.append(
            f"roadmap table IDs differ: missing={sorted(EXPECTED_IDS - set(rows))}, "
            f"unexpected={sorted(set(rows) - EXPECTED_IDS)}"
        )

    files_by_id: dict[str, list[Path]] = {}
    for path in STAGES.glob("R??*.md"):
        match = re.match(rf"({STAGE_ID})-", path.name)
        if match:
            files_by_id.setdefault(match.group(1), []).append(path)
    for stage_id in sorted(EXPECTED_IDS):
        files = files_by_id.get(stage_id, [])
        if len(files) != 1:
            errors.append(f"{stage_id} must have exactly one stage file; found {len(files)}")
            continue
        content = files[0].read_text(encoding="utf-8")
        if not re.search(rf"(?m)^# {re.escape(stage_id)}\b", content):
            errors.append(f"{files[0].relative_to(ROOT)} must have a matching {stage_id} heading")
        parity = re.search(rf"(?m)^Parity section:\s*`({STAGE_ID})`", content)
        if not parity or parity.group(1) != stage_id:
            errors.append(f"{files[0].relative_to(ROOT)} must name its own parity section")
        elif not re.search(rf"(?m)^## {re.escape(stage_id)}\b", matrix):
            errors.append(f"PARITY-MATRIX.md is missing section {stage_id}")

    for stage_id, (dependencies, _) in rows.items():
        unknown = dependencies - set(rows)
        if unknown:
            errors.append(f"{stage_id} has unknown dependencies: {sorted(unknown)}")

    visiting: set[str] = set()
    visited: set[str] = set()

    def visit(stage_id: str) -> None:
        if stage_id in visiting:
            errors.append(f"dependency cycle includes {stage_id}")
            return
        if stage_id in visited:
            return
        visiting.add(stage_id)
        for dependency in rows.get(stage_id, (set(), ""))[0]:
            if dependency in rows:
                visit(dependency)
        visiting.remove(stage_id)
        visited.add(stage_id)

    for stage_id in rows:
        visit(stage_id)

    if next_is_none:
        unfinished = [stage for stage, (_, status) in rows.items() if not status.startswith(("DONE", "DECLINED"))]
        approval_blocked = [
            stage
            for stage in unfinished
            if re.search(r"(?i)^BLOCKED \(awaiting (PDR|GO) approval\)$", rows[stage][1])
        ]
        actionable = [stage for stage in unfinished if stage not in approval_blocked]
        if actionable:
            errors.append(
                f"NEXT is none but these stages are not DONE/DECLINED or approval-blocked: {', '.join(actionable)}"
            )
        elif approval_blocked:
            # Keep NEXT unset when every unfinished stage is waiting on owner approval.
            print(f"NOTICE: NEXT is none; approval-blocked stages: {', '.join(approval_blocked)}")
    if next_id and next_id not in rows:
        errors.append(f"NEXT points to unknown stage {next_id}")
    elif next_id and rows[next_id][1].startswith("DONE"):
        errors.append(f"NEXT points to completed stage {next_id}")
    elif next_id and rows[next_id][1].startswith("BLOCKED"):
        reason = rows[next_id][1]
        if re.search(r"(?i)awaiting (PDR|GO) approval", reason):
            # Allowed by the PDR-batching rule in ROADMAP.md: informational only.
            print(f"NOTICE: NEXT={next_id} is {reason}: owner approval needed")
        else:
            errors.append(f"NEXT points to BLOCKED stage {next_id} without 'awaiting PDR/GO approval': {reason}")

    # --- D-18: single source of truth for stage status and verified test counts -----------------
    # Stage status and NEXT live only in the ROADMAP.md table. A verified test count may appear only in the dated
    # evidence of a ROADMAP.md status cell (R00.T06); live numbers come from the CI run summary. Historical records keep
    # dated snapshots. Every other Markdown file must link instead of copying a count or a stage status.
    # The test-count scan covers every maintained Markdown file, regardless of script or locale.
    count_ratio = re.compile(r"(?<![\d/.])\d+\s*/\s*\d+(?![\d/])")
    count_tests = re.compile(
        r"(?i)\b\d+\s+(?:[a-z-]+\s+){0,2}(?:tests?|passed|skipped|succeeded|failed)\b|(?<![A-Za-z\d])\d+\s+\u062a\u0633\u062a"
    )
    mentions_tests = re.compile(r"(?i)test|passed|skipped|\u062a\u0633\u062a")
    status_claim = re.compile(
        rf"\b{STAGE_ID}\b.*\b(?:DONE|TODO|DOING|BLOCKED|DECLINED)\b|"
        rf"\b(?:DONE|TODO|DOING|BLOCKED|DECLINED)\b.*\b{STAGE_ID}\b"
    )
    historical = {
        "PROGRESS.md",
        "PROGRESS-ROUTING.md",
        "CHANGELOG.md",
        "roadmap/AUDIT.md",
        "roadmap/REVIEW-01.md",
    }
    # Stage files, the template and the parity matrix legitimately talk about stage ids and statuses.
    status_exempt_prefixes = (
        "ROADMAP.md",
        "roadmap/stages/",
        "roadmap/STAGE-TEMPLATE.md",
        "roadmap/PARITY-MATRIX.md",
        "roadmap/BACKLOG.md",
    )
    skipped_dirs = {".git", "bin", "obj", "node_modules", "TestResults", "BenchmarkDotNet.Artifacts"}
    if tracked_files is not None:
        markdown_docs = [ROOT / path for path in tracked_files if path.endswith(".md")]
    else:
        markdown_docs = sorted(ROOT.rglob("*.md"))
    for doc in markdown_docs:
        rel_path = doc.relative_to(ROOT)
        rel = rel_path.as_posix()
        if not doc.exists() or skipped_dirs & set(rel_path.parts) or rel in historical:
            continue
        for number, line in enumerate(doc.read_text(encoding="utf-8").splitlines(), 1):
            if "check:allow-count" in line:
                continue
            in_status_table = rel == "ROADMAP.md" and line.startswith("| R")
            if in_status_table:
                continue
            if mentions_tests.search(line) and (count_ratio.search(line) or count_tests.search(line)):
                errors.append(
                    f"{rel}:{number} contains a hand-typed test count; record verified counts only in the ROADMAP.md "
                    "status cell and link to it or CI elsewhere (or add <!-- check:allow-count -->)"
                )
            if not rel.startswith(status_exempt_prefixes) and status_claim.search(line):
                errors.append(
                    f"{rel}:{number} repeats a stage status; ROADMAP.md is the only place for stage status "
                    "(link to it, or add <!-- check:allow-count -->)"
                )

    # --- REVIEW-01 additions -------------------------------------------------
    satisfied = ("DONE", "DECLINED")
    if next_id in rows:
        open_deps = [d for d in rows[next_id][0] if not rows[d][1].startswith(satisfied)]
        if open_deps:
            errors.append(f"NEXT={next_id} has unfinished dependencies: {sorted(open_deps)}")
    for stage_id, (_, status) in rows.items():
        files = files_by_id.get(stage_id, [])
        if len(files) != 1:
            continue
        text = files[0].read_text(encoding="utf-8")
        unchecked = len(re.findall(r"(?m)^- \[ \]", text))
        if status.startswith("DONE") and unchecked:
            errors.append(f"{stage_id} is DONE but its stage file has {unchecked} unchecked task(s)")
        if status.startswith("TODO") and not unchecked:
            errors.append(f"{stage_id} is TODO but its stage file has no unchecked task")
        if not status.startswith(("TODO", "DOING", "DONE", "BLOCKED", "DECLINED")):
            errors.append(f"{stage_id} has invalid status '{status}'")

    slnx = (ROOT / "Naravel.slnx").read_text(encoding="utf-8").replace("\\", "/")
    for proj in list(ROOT.glob("src/**/*.csproj")) + list(ROOT.glob("tests/**/*.csproj")) + list(ROOT.glob("samples/**/*.csproj")):
        if proj.relative_to(ROOT).as_posix() not in slnx:
            errors.append(f"{proj.relative_to(ROOT).as_posix()} is not in Naravel.slnx")

    # Documentation is maintained in English only. Reject translated documentation paths
    # and stale links in maintained documentation and contributor guidance.
    if tracked_files is not None:
        localized_docs = [
            path for path in tracked_files
            if re.search(r"(?:^|/)docs/fa/", path)
            or re.search(r"(?:^|/)docs/pdr/fa/", path)
            or re.search(r"(?:^|/)[^/]+\.fa\.md$", path)
        ]
        if localized_docs:
            errors.append(f"localized documentation is not maintained; remove these files: {localized_docs}")

        maintained_prefixes = ("docs/en/", "docs/pdr/en/", "docs/nuget/")
        maintained_exact = {
            "AGENTS.md", "CONTRIBUTING.md", "README.md", "CODE_OF_CONDUCT.md",
            "docs/README.md", ".github/PULL_REQUEST_TEMPLATE.md",
        }
        stale_doc_ref = re.compile(r"\]\([^)]*(?:docs/fa\b|docs/pdr/fa\b|(?:README|ROADMAP|CONTRIBUTING|CODE_OF_CONDUCT)\.fa\.md)")
        for path in tracked_files:
            if path not in maintained_exact and not path.startswith(maintained_prefixes):
                continue
            file_path = ROOT / path
            if not file_path.is_file():
                continue
            for number, line in enumerate(file_path.read_text(encoding="utf-8").splitlines(), 1):
                if stale_doc_ref.search(line):
                    errors.append(f"{path}:{number} links to removed translated documentation")

    # stage-file structure (STAGE-TEMPLATE.md)
    for stage_id, (_, status) in rows.items():
        files = files_by_id.get(stage_id, [])
        if len(files) != 1:
            continue
        text = files[0].read_text(encoding="utf-8")
        for key in ("Gate:", "Read:", "Touch:", "Out of scope:"):
            if not re.search(rf"(?m)^{re.escape(key)}", text):
                errors.append(f"{files[0].name} is missing a '{key}' line")
        if not status.startswith(("DONE", "DECLINED")) and stage_id != "R02":
            for line in re.findall(r"(?m)^- \[[ x]\] .*(?:\n  .*)*", text):
                if "**Accept:**" not in line:
                    errors.append(f"{files[0].name}: task without **Accept:** -> {line[:50]!r}")
            for tid in re.findall(r"\*\*(R\d{2}(?:\.\d+)?\.T\d{2})", text):
                if not tid.startswith(stage_id + "."):
                    errors.append(f"{files[0].name}: task id {tid} does not belong to {stage_id}")

    # default order must list each stage once and respect dependencies
    order_m = re.search(r"\*\*Default order:\*\*(.*?)\n\n", roadmap, re.S)
    if not order_m:
        errors.append("ROADMAP.md must contain a '**Default order:**' paragraph")
    else:
        first_line = order_m.group(1).split("Rationale")[0]
        order = re.findall(STAGE_ID, first_line)
        pending = {sid for sid, (_, st) in rows.items() if not st.startswith("DONE")}
        if sorted(order) != sorted(pending):
            errors.append(f"Default order must list every non-DONE stage exactly once; diff={sorted(set(order) ^ pending)}")
        else:
            pos = {sid: i for i, sid in enumerate(order)}
            for sid, (deps, _) in rows.items():
                for d in deps:
                    if sid in pos and d in pos and pos[d] > pos[sid]:
                        errors.append(f"Default order puts {sid} before its dependency {d}")
            if not next_is_none:
                expected_next = next(
                    (
                        sid
                        for sid in order
                        if sid in rows
                        and not rows[sid][1].startswith(("DONE", "DECLINED"))
                        and all(
                            dependency in rows and rows[dependency][1].startswith(("DONE", "DECLINED"))
                            for dependency in rows[sid][0]
                        )
                    ),
                    None,
                )
                if next_id != expected_next:
                    errors.append(
                        f"NEXT={next_id} must point to the first ready stage in Default order ({expected_next})"
                    )

    for od in range(1, 10):
        if f"OD-0{od}" not in roadmap:
            errors.append(f"ROADMAP.md is missing decision OD-0{od}")

    if errors:
        return fail(errors)
    print(f"Roadmap valid: {len(rows)} stages, {len(files_by_id)} stage files, NEXT={next_id}.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
