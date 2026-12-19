#!/usr/bin/env python3
"""Turnkey PlayStation 1 Semantic-Only Decomp Bootstrapper (`ps1_semantic_bootstrap.py`).

Inspects a retail `.bin`/`.iso` disc image or `PS-X EXE` read-only via `ps1_exe_inspector.py`,
scaffolds `<game_dir>/decomp/` (`config/decomp_mode.json`, `config/overrides.json`,
`config/symbol_addrs.txt`, `config/splat_draft.yaml`, `docs/ps1_inspect.json`,
`include/common.h`, `src/game/`, `src/psyq/`, `tools/decomp_tools.py`), and emits
initial `docs/progress/summary.json` via `semantic_verify.py --platform ps1`.
"""
from __future__ import annotations

import argparse
import json
from pathlib import Path
import re
import subprocess
import sys

INTAKE_DIR = Path(__file__).resolve().parent
PS1_ROOT = INTAKE_DIR.parents[1]
HUB_ROOT = PS1_ROOT.parent
SEMANTIC_VERIFY = HUB_ROOT / "utilities" / "decomp_tools" / "scripts" / "semantic_verify.py"

sys.path.insert(0, str(INTAKE_DIR))
import ps1_exe_inspector  # noqa: E402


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

#endif /* COMMON_H */
"""


def inspect_target(tpath: Path) -> dict:
    report: dict = {"target": str(tpath).replace("\\", "/")}
    with tpath.open("rb") as f:
        head = f.read(8)
        if head == b"PS-X EXE":
            f.seek(0)
            blob = f.read()
            report["input_kind"] = "psx_exe"
            report["boot_exe"] = ps1_exe_inspector.parse_psx_exe(blob, tpath.name)
        else:
            geom = ps1_exe_inspector.detect_sector_geometry(f)
            if not geom:
                raise ValueError(f"Unrecognized PS1 image/binary: {tpath}")
            stride, data_off = geom
            vol_id, files = ps1_exe_inspector.walk_iso_files(f, stride, data_off)
            report["input_kind"] = f"disc_{stride}"
            report["sector_stride"] = stride
            report["data_offset"] = data_off
            report["volume_id"] = vol_id
            report["iso_file_count"] = len(files)
            by_low = {p.lower(): (p, l, s) for p, l, s in files}
            cnf_data = {}
            if "system.cnf" in by_low:
                _, clba, csz = by_low["system.cnf"]
                cnf_txt = ps1_exe_inspector.read_iso_bytes(f, clba, csz, stride, data_off).decode("ascii", errors="replace")
                cnf_data = ps1_exe_inspector.parse_system_cnf(cnf_txt)
            report["system_cnf"] = cnf_data
            boot_val = cnf_data.get("BOOT", "cdrom:\\PSX.EXE;1")
            boot_rel = boot_val.replace("cdrom:", "").lstrip("\\/").split(";")[0].replace("\\", "/")
            boot_entry = by_low.get(boot_rel.lower())
            if not boot_entry:
                bn = boot_rel.split("/")[-1].lower()
                for k, v in by_low.items():
                    if k.split("/")[-1] == bn:
                        boot_entry = v
                        break
            if boot_entry:
                bpath, blba, bsz = boot_entry
                exe_blob = ps1_exe_inspector.read_iso_bytes(f, blba, bsz, stride, data_off)
                report["boot_exe"] = ps1_exe_inspector.parse_psx_exe(exe_blob, bpath)
                report["boot_exe"]["lba"] = blba
    return report


def make_wrapper(slug: str) -> str:
    return f'''#!/usr/bin/env python3
"""Project bridge for shared R:\\Decompilation\\utilities\\decomp_tools (PS1 Semantic-Only)."""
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
        "m2c": [str(tools / "m2c_run.py"), "--repo", str(ROOT), "-t", "mipsel-gcc-c"],
        "ctx": [str(tools / "m2ctx_gen.py"), "--repo", str(ROOT)],
        "fnpack": [str(tools / "fnpack.py"), "--repo", str(ROOT), "-t", "mipsel-gcc-c"],
        "namepack": [str(tools / "namepack.py"), "rank", "--repo", str(ROOT)],
        "fields": [str(tools / "namepack.py"), "fields", "--repo", str(ROOT)],
        "verify": [str(tools / "semantic_verify.py"), "--repo", str(ROOT), "--platform", "ps1"],
        "bridge": [str(tools / "semantic_bridge_gen.py"), "--platform", "ps1", "--manifest", str(ROOT / "config" / "overrides.json"), "--out-dir", str(ROOT / "bridge")],
    }}
    return subprocess.call([sys.executable, *mapping[args.cmd], *rest], cwd=ROOT)


if __name__ == "__main__":
    raise SystemExit(main())
'''


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("target", type=Path, help="Path to PS1 .bin/.iso disc image or PS-X EXE")
    ap.add_argument("--title", default=None, help="Game display title (defaults to cleaned filename)")
    ap.add_argument("--out-dir", type=Path, default=None, help="Game root directory (defaults to PlayStation 1/games/<Title>)")
    ap.add_argument("--dry-run", action="store_true", help="Inspect only without writing files")
    args = ap.parse_args()

    tpath = args.target.resolve()
    if not tpath.is_file():
        print(f"[ps1_bootstrap] Target not found: {tpath}", file=sys.stderr)
        return 2

    report = inspect_target(tpath)
    be = report.get("boot_exe", {})
    clean_name = re.sub(r"\s*[\(\[][^\)\]]*[\)\]]", "", tpath.stem).strip() or tpath.stem
    title = args.title or clean_name
    slug = re.sub(r"[^A-Za-z0-9_]+", "_", title.lower()).strip("_") or "ps1game"

    if args.dry_run:
        print(f"[ps1_bootstrap] DRY RUN: {title} | exe={be.get('exe_name', '?')} | t_size={be.get('t_size', 0):,} B")
        return 0

    game_dir = args.out_dir.resolve() if args.out_dir else (PS1_ROOT / "games" / title)
    decomp_dir = game_dir / "decomp"
    for sub in (
        decomp_dir / "config",
        decomp_dir / "docs" / "progress",
        decomp_dir / "include",
        decomp_dir / "src" / "game",
        decomp_dir / "src" / "psyq",
        decomp_dir / "bridge",
        decomp_dir / "tools",
    ):
        sub.mkdir(parents=True, exist_ok=True)

    (decomp_dir / "docs" / "ps1_inspect.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    if be:
        (decomp_dir / "config" / "splat_draft.yaml").write_text(ps1_exe_inspector.make_splat_draft(be), encoding="utf-8")

    mode_cfg = {
        "mode": "semantic",
        "platform": "ps1",
        "game": title,
        "binary_id": be.get("exe_name", "PS-X EXE"),
        "verify_label": "Semantic C99 + PsyCross",
        "compiler": "clang -std=gnu99",
        "sdk_policy": "quarantined",
    }
    (decomp_dir / "config" / "decomp_mode.json").write_text(json.dumps(mode_cfg, indent=2) + "\n", encoding="utf-8")

    ov_path = decomp_dir / "config" / "overrides.json"
    if not ov_path.exists():
        ov_path.write_text(
            json.dumps({"platform": "ps1", "headers": ["../include/common.h"], "float_epsilon": 0.0, "functions": []}, indent=2) + "\n",
            encoding="utf-8",
        )

    sym_path = decomp_dir / "config" / "symbol_addrs.txt"
    if not sym_path.exists():
        pc0 = be.get("pc0", "0x80010000")
        sym_path.write_text(
            f"// Semantic Decomp Symbol Table: {title} ({be.get('exe_name', 'PS-X EXE')})\n"
            f"// Psy-Q hits: {', '.join(be.get('psyq_fingerprints', []))}\n\n"
            f"entrypoint = {pc0}; // type:func\n",
            encoding="utf-8",
        )

    common_h = decomp_dir / "include" / "common.h"
    if not common_h.exists():
        common_h.write_text(COMMON_H, encoding="utf-8")

    (decomp_dir / "tools" / "decomp_tools.py").write_text(make_wrapper(slug), encoding="utf-8")

    if SEMANTIC_VERIFY.is_file():
        subprocess.call(
            [sys.executable, str(SEMANTIC_VERIFY), "--repo", str(decomp_dir), "--platform", "ps1", "--init-catalog"],
            cwd=decomp_dir,
        )

    print(f"[ps1_bootstrap] Ready: {decomp_dir}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
