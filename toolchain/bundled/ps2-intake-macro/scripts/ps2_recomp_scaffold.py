#!/usr/bin/env python3
"""
ps2_recomp_scaffold.py — Promote Functions from Vanilla `recomp/src/` -> Modded `decomp/src/`
=============================================================================================
Keeps `games/<Game Name>/recomp/src/` untouched as your clean Vanilla Static Recomp
reference, and copies selected C++ function files (by address or function name)
into `games/<Game Name>/decomp/src/` ready for semantic cleanup and modding.

Usage:
  python ps2_recomp_scaffold.py "R:/Golem and Kiln/Kiln/semantic/King's Field IV" --promote 00100008 0014A200
"""

from __future__ import annotations

import argparse
import shutil
import sys
from pathlib import Path


def promote_functions(game_dir: Path, selectors: list[str]) -> int:
    recomp_src = game_dir / "recomp" / "src"
    decomp_src = game_dir / "decomp" / "src"
    if not recomp_src.exists():
        print(f"[ERROR] Vanilla recomp/src not found: {recomp_src}", file=sys.stderr)
        return 1
    decomp_src.mkdir(parents=True, exist_ok=True)

    all_cpp = list(recomp_src.rglob("*.cpp"))
    copied = 0
    for sel in selectors:
        needle = sel.lower().replace("0x", "")
        matches = [f for f in all_cpp if needle in f.name.lower()]
        if not matches:
            print(f"[WARN] No file in recomp/src matched '{sel}'")
            continue
        for src_file in matches:
            dst_file = decomp_src / src_file.name
            if dst_file.exists():
                print(f"[SKIP] Already exists in decomp/src: {dst_file.name}")
            else:
                shutil.copy2(src_file, dst_file)
                print(f"[PROMOTED] recomp/src/{src_file.name} -> decomp/src/{dst_file.name}")
                copied += 1
    print(f"[Done] Promoted {copied} file(s) into {decomp_src}")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Promote C++ files from vanilla recomp/src into modded decomp/src.")
    parser.add_argument("game_dir", type=Path, help="Path to games/<Game Name>")
    parser.add_argument("--promote", nargs="+", default=[], help="Function addresses or name substrings to copy to decomp/src")
    args = parser.parse_args()

    if not args.promote:
        print(f"[Info] Pass --promote <addr_or_name> to copy vanilla recomp files into {args.game_dir / 'decomp' / 'src'}")
        return 0
    return promote_functions(args.game_dir.resolve(), args.promote)


if __name__ == "__main__":
    raise SystemExit(main())
