#!/usr/bin/env python3
"""Batch Semantic Decompilation Auditor (`audit_all_decomps.py`).

Runs `semantic_verify.py --strict` across every `semantic/<Game>/decomp` workspace
to compute honest new `% complete` scores under Kiln's current standards, compare
against each project's previous `docs/progress/summary.json`, and produce a triage
table so you can decide which games warrant another polish or rework pass.

Usage:
  python3 audit_all_decomps.py                  # Full dry-run preview (live progress, no files modified)
  python3 audit_all_decomps.py --fast           # ~5-15s lint-only preview (--skip-clang, dry-run)
  python3 audit_all_decomps.py --apply          # Persist updated summary.json & badges
  python3 audit_all_decomps.py --only "echo"    # Filter by substring
  python3 audit_all_decomps.py --out report.md  # Save Markdown table to file
"""
from __future__ import annotations

import argparse
import datetime
import json
from pathlib import Path
import subprocess
import sys
import time
from typing import Any

SCRIPT_DIR = Path(__file__).resolve().parent
VERIFY_SCRIPT = SCRIPT_DIR / "semantic_verify.py"
DEFAULT_SEMANTIC_ROOT = SCRIPT_DIR.parents[2] / "semantic"


def load_json_if(path: Path) -> dict[str, Any]:
    if not path.is_file():
        return {}
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
        return data if isinstance(data, dict) else {}
    except Exception:
        return {}


def has_c_sources(decomp_dir: Path) -> bool:
    src_dir = decomp_dir / "src"
    if not src_dir.is_dir():
        return False
    return any(src_dir.rglob("*.c"))


def format_top_rules(refuse_by_rule: dict[str, int], limit: int = 3) -> str:
    if not refuse_by_rule:
        return "—"
    ordered = sorted(refuse_by_rule.items(), key=lambda kv: (-kv[1], kv[0]))[:limit]
    return ", ".join(f"{k}={v}" for k, v in ordered)


def classify_triage(
    old_pct: float,
    new_pct: float,
    refuse_total: int,
    nul_corrupt: int,
) -> str:
    if nul_corrupt > 0:
        return "Corrupt (Fix NUL)"
    if refuse_total == 0 and new_pct >= 99.9:
        return "Clean (Pass)"
    if old_pct < 99.0 and new_pct < 99.0:
        return "WIP"
    drop = old_pct - new_pct
    if refuse_total > 0 and drop <= 5.0 and refuse_total <= 25:
        return "Quick Fix"
    return "Rework Candidate"


def parse_json_summary(stdout: str) -> dict[str, Any] | None:
    for line in reversed(stdout.splitlines()):
        if line.startswith("JSON_SUMMARY: "):
            try:
                data = json.loads(line[len("JSON_SUMMARY: "):])
                return data if isinstance(data, dict) else None
            except Exception:
                return None
    return None


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument(
        "--semantic-root",
        type=Path,
        default=DEFAULT_SEMANTIC_ROOT,
        help="Root directory containing <Game>/decomp projects (default: Kiln/semantic)",
    )
    ap.add_argument(
        "--apply",
        action="store_true",
        help="Write updated summary.json, readability.json, and badges (default is non-destructive dry-run)",
    )
    ap.add_argument(
        "--fast",
        action="store_true",
        help="Fast lint-only preview (--skip-clang --dry-run); skips clang and llvm-nm",
    )
    ap.add_argument(
        "--timeout",
        type=int,
        default=240,
        help="Per-project timeout in seconds (default: 240)",
    )
    ap.add_argument(
        "--only",
        type=str,
        default=None,
        help="Case-insensitive substring filter for game folder names",
    )
    ap.add_argument(
        "--include-empty",
        action="store_true",
        help="Include decomp folders with zero .c files and no existing summary.json",
    )
    ap.add_argument(
        "--check-format",
        action="store_true",
        help="Forward --check-format to semantic_verify.py",
    )
    ap.add_argument(
        "--out",
        type=Path,
        default=None,
        help="Optional path to write the Markdown audit report",
    )
    args = ap.parse_args()

    if args.fast and args.apply:
        print("[audit_all_decomps] error: --fast cannot be combined with --apply (run without --fast to persist compiled scores)", file=sys.stderr)
        return 2

    semantic_root = args.semantic_root.resolve()
    if not semantic_root.is_dir():
        print(f"[audit_all_decomps] semantic root not found: {semantic_root}", file=sys.stderr)
        return 2
    if not VERIFY_SCRIPT.is_file():
        print(f"[audit_all_decomps] verifier not found: {VERIFY_SCRIPT}", file=sys.stderr)
        return 2

    only_needle = args.only.lower() if args.only else None
    candidates: list[tuple[str, Path]] = []
    for entry in sorted(semantic_root.iterdir(), key=lambda p: p.name.lower()):
        if not entry.is_dir():
            continue
        if only_needle and only_needle not in entry.name.lower():
            continue
        decomp_dir = entry / "decomp"
        if not decomp_dir.is_dir():
            continue
        summary_path = decomp_dir / "docs" / "progress" / "summary.json"
        if not args.include_empty and not summary_path.is_file() and not has_c_sources(decomp_dir):
            continue
        candidates.append((entry.name, decomp_dir))

    if args.fast:
        mode_label = "FAST LINT-ONLY DRY-RUN (clang skipped)"
    elif args.apply:
        mode_label = "APPLY (writing updated summary.json)"
    else:
        mode_label = "DRY-RUN (preview only)"
    print(f"[audit_all_decomps] mode={mode_label} | root={semantic_root} | projects={len(candidates)} | timeout={args.timeout}s", flush=True)

    rows: list[dict[str, Any]] = []
    total = len(candidates)
    interrupted = False
    try:
        for idx, (name, decomp_dir) in enumerate(candidates, 1):
            old_sum = load_json_if(decomp_dir / "docs" / "progress" / "summary.json")
            old_measures = old_sum.get("measures", {}) if isinstance(old_sum.get("measures"), dict) else {}
            old_pct = round(float(old_measures.get("complete_code_percent", 0.0) or 0.0), 2)
            old_platform = str(old_sum.get("platform") or "?")

            cmd = [
                sys.executable,
                str(VERIFY_SCRIPT),
                "--repo",
                str(decomp_dir),
                "--strict",
                "--max-diagnostics",
                "0",
                "--json-summary",
            ]
            if not args.apply or args.fast:
                cmd.append("--dry-run")
            if args.fast:
                cmd.append("--skip-clang")
            if args.check_format:
                cmd.append("--check-format")

            print(f"[{idx:2d}/{total}] {name} ... ", end="", flush=True)
            t0 = time.monotonic()
            try:
                proc = subprocess.run(cmd, capture_output=True, text=True, errors="replace", timeout=args.timeout)
            except subprocess.TimeoutExpired:
                elapsed = time.monotonic() - t0
                print(f"TIMEOUT (>{args.timeout}s)", flush=True)
                rows.append({
                    "game": name,
                    "platform": old_platform.upper(),
                    "old_pct": old_pct,
                    "new_pct": old_pct,
                    "delta": 0.0,
                    "refuse_total": -1,
                    "top_refuse": f"timeout>{args.timeout}s",
                    "flag_total": 0,
                    "untagged": 0,
                    "trace_only": 0,
                    "clang": "t/o",
                    "triage": "Timeout",
                    "standards_version": "?",
                })
                continue

            elapsed = time.monotonic() - t0
            js = parse_json_summary(proc.stdout)
            if js is None:
                print(f"ERROR ({elapsed:.1f}s)", flush=True)
                rows.append({
                    "game": name,
                    "platform": old_platform.upper(),
                    "old_pct": old_pct,
                    "new_pct": old_pct,
                    "delta": 0.0,
                    "refuse_total": -1,
                    "top_refuse": "verifier-error",
                    "flag_total": 0,
                    "untagged": 0,
                    "trace_only": 0,
                    "clang": "err",
                    "triage": "Error",
                    "standards_version": "?",
                })
                continue

            new_pct = round(float(js.get("complete_code_percent", 0.0) or 0.0), 2)
            refuse_total = int(js.get("refuse_total", 0) or 0)
            refuse_by_rule = js.get("refuse_by_rule", {}) if isinstance(js.get("refuse_by_rule"), dict) else {}
            flag_total = int(js.get("flag_total", 0) or 0)
            flag_by_rule = js.get("flag_by_rule", {}) if isinstance(js.get("flag_by_rule"), dict) else {}
            nul_corrupt = int(js.get("nul_corrupt_files", 0) or 0)
            clang_ok = int(js.get("clang_ok", 0) or 0)
            clang_total = int(js.get("clang_total", 0) or 0)
            clang_skipped = bool(js.get("clang_skipped", False))
            clang_str = "skip" if clang_skipped else f"{clang_ok}/{clang_total}"

            print(
                f"{old_pct:.2f}% -> {new_pct:.2f}% | refuse={refuse_total} | flags={flag_total} | "
                f"clang={clang_str} ({elapsed:.1f}s)",
                flush=True,
            )

            rows.append({
                "game": name,
                "platform": str(js.get("platform") or old_platform).upper(),
                "old_pct": old_pct,
                "new_pct": new_pct,
                "delta": round(new_pct - old_pct, 2),
                "refuse_total": refuse_total,
                "top_refuse": format_top_rules(refuse_by_rule),
                "flag_total": flag_total,
                "untagged": int(flag_by_rule.get("untagged_provenance", 0) or 0),
                "trace_only": int(flag_by_rule.get("trace_only_overrides", 0) or 0),
                "clang": clang_str,
                "triage": classify_triage(old_pct, new_pct, refuse_total, nul_corrupt),
                "standards_version": str(js.get("standards_version") or "?"),
            })
    except KeyboardInterrupt:
        interrupted = True
        print(f"\n[audit_all_decomps] Interrupted after {len(rows)}/{total} projects; printing partial results...", flush=True)

    std_ver = rows[0]["standards_version"] if rows else "?"
    today = datetime.datetime.now(datetime.timezone.utc).date().isoformat()
    lines = [
        f"# Kiln Semantic Decomp Audit — {today} (`standards {std_ver}`, `{mode_label}`)",
        "",
        "| Game | Platform | Old % | New % | Delta | Refuse | Top Refuse Rules | Flag Debt | Clang | Triage |",
        "| :--- | :--- | ---: | ---: | ---: | ---: | :--- | ---: | :---: | :--- |",
    ]
    for r in rows:
        delta_str = f"{r['delta']:+.2f}%" if r["refuse_total"] >= 0 else "n/a"
        refuse_str = str(r["refuse_total"]) if r["refuse_total"] >= 0 else "ERR"
        lines.append(
            f"| {r['game']} | {r['platform']} | {r['old_pct']:.2f}% | {r['new_pct']:.2f}% | "
            f"{delta_str} | {refuse_str} | {r['top_refuse']} | {r['flag_total']} | {r['clang']} | {r['triage']} |"
        )

    counts: dict[str, int] = {}
    for r in rows:
        counts[r["triage"]] = counts.get(r["triage"], 0) + 1
    summary_line = ", ".join(f"{k}={v}" for k, v in sorted(counts.items())) or "none"
    lines.extend([
        "",
        f"**Totals ({len(rows)} projects):** {summary_line}",
    ])
    if not args.apply or args.fast:
        lines.append("")
        lines.append("> Preview only — re-run with `--apply` (without `--fast`) to persist the updated `% complete` scores into each project's `docs/progress/summary.json` and badges.")

    report = "\n".join(lines) + "\n"
    print("")
    print(report)

    if args.out is not None:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        args.out.write_text(report, encoding="utf-8")
        print(f"[audit_all_decomps] wrote report: {args.out}")

    return 130 if interrupted else 0


if __name__ == "__main__":
    raise SystemExit(main())
