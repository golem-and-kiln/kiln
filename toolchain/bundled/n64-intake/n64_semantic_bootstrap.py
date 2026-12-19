#!/usr/bin/env python3
"""Turnkey Nintendo 64 Semantic-Only Decomp Bootstrapper (`n64_semantic_bootstrap.py`).

Inspects a retail `.z64`/`.v64`/`.n64` ROM read-only via `n64_rom_inspector.py`,
scaffolds `<game_dir>/recomp/` (untouched N64Recomp + RT64 Truth Oracle placeholder)
and `<game_dir>/decomp/` (pure Studio C99 workspace + semantic bridge manifest +
shared decomp_tools wrapper), and runs `semantic_verify.py --init-catalog` to
emit initial `docs/progress/summary.json`.
"""
from __future__ import annotations

import argparse
import json
from pathlib import Path
import re
import subprocess
import sys

INTAKE_DIR = Path(__file__).resolve().parent
N64_ROOT = INTAKE_DIR.parents[1]
HUB_ROOT = N64_ROOT.parent
DECOMP_TOOLS_SCRIPTS = HUB_ROOT / "utilities" / "decomp_tools" / "scripts"
SEMANTIC_VERIFY = DECOMP_TOOLS_SCRIPTS / "semantic_verify.py"

sys.path.insert(0, str(INTAKE_DIR))
import n64_rom_inspector  # noqa: E402


COMMON_H = """#ifndef COMMON_H
#define COMMON_H

#include <stdint.h>
#include <stddef.h>

typedef uint8_t  u8;
typedef int8_t   s8;
typedef uint16_t u16;
typedef int16_t  s16;
typedef uint32_t u32;
typedef int32_t  s32;
typedef uint64_t u64;
typedef int64_t  s64;
typedef float    f32;
typedef double   f64;

#ifndef TRUE
#define TRUE 1
#endif
#ifndef FALSE
#define FALSE 0
#endif
#ifndef ABS
#define ABS(x) ((x) < 0 ? -(x) : (x))
#endif
#ifndef ARRAY_COUNT
#define ARRAY_COUNT(a) (sizeof(a) / sizeof((a)[0]))
#endif
#ifndef STATIC_ASSERT
#define STATIC_ASSERT(cond, msg) _Static_assert((cond), msg)
#endif

#endif /* COMMON_H */
"""


def make_wrapper(slug: str) -> str:
    return f'''#!/usr/bin/env python3
"""Project bridge for shared R:\\Decompilation\\utilities\\decomp_tools (N64 Semantic-Only)."""
from __future__ import annotations

import argparse
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parent.parent


def find_decomp_tools() -> Path:
    for base in (ROOT, *ROOT.parents):
        cand = base / "utilities" / "decomp_tools"
        if (cand / "m2c").is_dir():
            return cand
    for cand in (Path("R:/Decompilation/utilities/decomp_tools"),):
        if cand.is_dir():
            return cand
    raise FileNotFoundError("Cannot locate Decompilation/utilities/decomp_tools")


def main() -> int:
    parser = argparse.ArgumentParser(description="{slug} semantic decomp bridge.")
    sub = parser.add_subparsers(dest="cmd", required=True)
    for name in ("m2c", "ctx", "fnpack", "namepack", "fields", "verify", "bridge"):
        sub.add_parser(name)
    args, rest = parser.parse_known_args()
    tools = find_decomp_tools() / "scripts"
    mapping = {{
        "m2c": [str(tools / "m2c_run.py"), "--repo", str(ROOT)],
        "ctx": [str(tools / "m2ctx_gen.py"), "--repo", str(ROOT)],
        "fnpack": [str(tools / "fnpack.py"), "--repo", str(ROOT)],
        "namepack": [str(tools / "namepack.py"), "rank", "--repo", str(ROOT)],
        "fields": [str(tools / "namepack.py"), "fields", "--repo", str(ROOT)],
        "verify": [str(tools / "semantic_verify.py"), "--repo", str(ROOT), "--platform", "n64"],
        "bridge": [str(tools / "semantic_bridge_gen.py"), "--platform", "n64", "--manifest", str(ROOT / "config" / "overrides.json"), "--out-dir", str(ROOT / "bridge")],
    }}
    return subprocess.call([sys.executable, *mapping[args.cmd], *rest], cwd=ROOT)


if __name__ == "__main__":
    raise SystemExit(main())
'''


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("rom", type=Path, help="Path to retail .z64 / .v64 / .n64 ROM (read-only)")
    ap.add_argument("--out-dir", type=Path, default=None, help="Game root directory (defaults to rom.parent)")
    ap.add_argument("--title", default=None, help="Override display title")
    ap.add_argument("--dry-run", action="store_true", help="Inspect only without writing files")
    args = ap.parse_args()

    rom_path = args.rom.resolve()
    if not rom_path.is_file():
        print(f"[n64_bootstrap] ROM not found: {rom_path}", file=sys.stderr)
        return 2

    info = n64_rom_inspector.inspect_rom(rom_path)
    game_dir = args.out_dir.resolve() if args.out_dir else rom_path.parent
    title = args.title or game_dir.name or info.get("title") or rom_path.stem
    slug = re.sub(r"[^A-Za-z0-9_]+", "_", title.lower()).strip("_") or "n64game"

    if args.dry_run:
        print(f"[n64_bootstrap] DRY RUN: {title} ({info['game_id']}) | {info['compiler_guess']} | ~{info['text_kb']} KB .text | {info['jr_ra_count']} jr $ra")
        return 0

    recomp_dir = game_dir / "recomp"
    decomp_dir = game_dir / "decomp"
    for sub in (
        recomp_dir / "src",
        decomp_dir / "config",
        decomp_dir / "docs" / "progress",
        decomp_dir / "include",
        decomp_dir / "src" / "game",
        decomp_dir / "src" / "libultra",
        decomp_dir / "bridge",
        decomp_dir / "tools",
    ):
        sub.mkdir(parents=True, exist_ok=True)

    recomp_readme = recomp_dir / "README.md"
    if not recomp_readme.exists():
        recomp_readme.write_text(
            f"# {title} — Untouched `N64Recomp` + `RT64` Truth Oracle\n\n"
            "Keep `recomp/src/` 100% untouched as the hardware-faithful Truth Oracle.\n"
            "Author clean Studio C99 in `../decomp/src/` and bridge via `semantic_bridge_gen.py --platform n64`.\n",
            encoding="utf-8",
        )

    (decomp_dir / "docs" / "rom_inspect.json").write_text(json.dumps(info, indent=2) + "\n", encoding="utf-8")
    (decomp_dir / "config" / "splat_draft.yaml").write_text(n64_rom_inspector.make_splat_draft(info), encoding="utf-8")

    mode_cfg = {
        "mode": "semantic",
        "platform": "n64",
        "game": title,
        "binary_id": info.get("game_id", "N64"),
        "verify_label": "Semantic C99 + Oracle",
        "compiler": "clang -std=gnu99",
        "target_compiler": info.get("compiler_guess", "IDO"),
        "sdk_policy": "quarantined",
        "oracle_repo": "../recomp",
    }
    (decomp_dir / "config" / "decomp_mode.json").write_text(json.dumps(mode_cfg, indent=2) + "\n", encoding="utf-8")

    overrides_path = decomp_dir / "config" / "overrides.json"
    if not overrides_path.exists():
        overrides_path.write_text(
            json.dumps(
                {
                    "platform": "n64",
                    "headers": ["../include/common.h"],
                    "float_epsilon": 0.0,
                    "functions": [],
                },
                indent=2,
            ) + "\n",
            encoding="utf-8",
        )

    sym_path = decomp_dir / "config" / "symbol_addrs.txt"
    if not sym_path.exists():
        sym_path.write_text(
            f"// Semantic Decomp Symbol Table: {title} ({info.get('game_id', 'N64')}, {info.get('cic', '')})\n"
            f"// Target compiler fingerprint: {info.get('compiler_guess', 'unknown')} | z64 SHA-1: {info.get('z64_sha1', '')}\n\n"
            f"entrypoint = {info['entry_pc']}; // type:func\n",
            encoding="utf-8",
        )

    common_h = decomp_dir / "include" / "common.h"
    if not common_h.exists():
        common_h.write_text(COMMON_H, encoding="utf-8")

    wrapper = decomp_dir / "tools" / "decomp_tools.py"
    wrapper.write_text(make_wrapper(slug), encoding="utf-8")

    report_md = decomp_dir / "docs" / "BOOTSTRAP_REPORT.md"
    report_md.write_text(
        "\n".join([
            f"# N64 Semantic Bootstrap — {title} (`{info.get('game_id', '')}`)",
            "",
            f"- **ROM (Read-Only):** `{rom_path.name}` ({info['rom_mb']} MiB, `{info['format']}`, `.z64` SHA-1 `{info['z64_sha1']}`)",
            f"- **CIC / Entry:** `{info['cic']}` | `{info['entry_pc']}`",
            f"- **Source Compiler Fingerprint:** `{info['compiler_guess']}` (semantic host build uses `clang -std=gnu99`)",
            f"- **Code Span:** `~{info['text_kb']} KB` `.text` across `{len(info['code_regions'])}` regions (`{info['jr_ra_count']}` `jr $ra`, `{info['prologs_nonleaf']}` non-leaf prologs)",
            f"- **Markers:** {', '.join(info['markers']) if info['markers'] else 'none'}",
            "",
            "## Semantic-Only Workflow",
            "1. Generate the untouched `N64Recomp` + `RT64` oracle inside `recomp/`.",
            "2. Quarantine `libultra` / RSP microcodes / decompression first in `config/symbol_addrs.txt`.",
            "3. Lift studio C99 into `decomp/src/game/` via `splat64` + `m2c` + Ghidra 12.2 (`MIPS:BE:32:default`).",
            "4. Register lifted functions in `config/overrides.json` and run `python tools/decomp_tools.py bridge`.",
            "5. Run `python tools/decomp_tools.py verify --observer` after each milestone.",
            "",
        ]),
        encoding="utf-8",
    )

    if SEMANTIC_VERIFY.is_file():
        subprocess.call(
            [sys.executable, str(SEMANTIC_VERIFY), "--repo", str(decomp_dir), "--platform", "n64", "--init-catalog"],
            cwd=decomp_dir,
        )

    print(f"[n64_bootstrap] Ready: {decomp_dir}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
