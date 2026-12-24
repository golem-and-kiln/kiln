#!/usr/bin/env python3
"""Scaffold Clean-Room `include/common.h`, `include/hw/`, and `include/sdk/` Starter Headers.

Ensures every semantic decomp keeps clean-room hardware macros and SDK types under
`include/` (never `src/sce/`, `src/libultra/`, or `src/psyq/`), so clean-room exports
via `Golem.exe --export-decomp` compile 100% standalone after vendor C trees are stripped.
"""
from __future__ import annotations

import argparse
from pathlib import Path
import shutil

TEMPLATES_ROOT = Path(__file__).resolve().parent / "templates"


def scaffold_headers(platform: str, repo: Path, force: bool = False) -> tuple[list[str], list[str]]:
    src_inc = TEMPLATES_ROOT / platform.lower() / "include"
    if not src_inc.is_dir():
        raise FileNotFoundError(f"Template include directory not found for {platform}: {src_inc}")

    dst_inc = repo / "include"
    written: list[str] = []
    skipped: list[str] = []

    for src in sorted(src_inc.rglob("*.h")):
        rel = src.relative_to(src_inc)
        dst = dst_inc / rel
        if dst.exists() and not force:
            skipped.append(rel.as_posix())
            continue
        dst.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(src, dst)
        written.append(rel.as_posix())

    return written, skipped


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--platform", choices=("ps2", "n64", "ps1", "wiiu"), required=True, help="Console platform")
    ap.add_argument("--repo", type=Path, required=True, help="Target semantic/<Game>/decomp directory")
    ap.add_argument("--force", action="store_true", help="Overwrite existing headers if already present")
    args = ap.parse_args()

    repo = args.repo.resolve()
    written, skipped = scaffold_headers(args.platform, repo, force=args.force)
    print(
        f"[init_clean_headers] {args.platform.upper()} -> {repo / 'include'} | "
        f"written={len(written)} {written} | skipped={len(skipped)} {skipped}"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
