#!/usr/bin/env python3
"""
Two-Way Ghidra Type-Feedback & Re-Decompile Driver (`ghidra_apply_types_and_redump.py`)
=======================================================================================
Pushes verified C headers (`acknex_types.h`, `reconstructed_structs.h`), `symbols.json`
names/calling conventions, and optional companion DLL export signatures back into
Ghidra 12.2, then re-decompiles every function so Ghidra's SSA type engine resolves
struct pointers, field names, and pushed arguments cleanly.

Usage:
  python pipeline/scripts/ghidra_apply_types_and_redump.py <binary> -o <dump_dir> \
      --symbols <symbols.json> --headers <h1;h2> [--keep-project]
"""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from typing import Any

PIPELINE_ROOT = Path(__file__).resolve().parent.parent
REPO_ROOT = PIPELINE_ROOT.parent
TOOLCHAIN_ROOT = PIPELINE_ROOT.parent
UTILITIES_ROOT = REPO_ROOT / "utilities"


def _resolve_tool_dir(scope_subpath: str, legacy_dir: Path, marker_rel: str) -> Path:
    candidates = [
        TOOLCHAIN_ROOT / "pc" / scope_subpath,
        TOOLCHAIN_ROOT / "shared" / scope_subpath,
        legacy_dir,
    ]
    for base in candidates:
        if not base.exists():
            continue
        if (base / marker_rel).exists():
            return base
        for sub in base.iterdir():
            if sub.is_dir() and (sub / marker_rel).exists():
                return sub
    return candidates[0]


IS_WINDOWS = os.name == "nt"
JAVA_MARKER = "bin/java.exe" if IS_WINDOWS else "bin/java"
ANALYZE_HEADLESS_MARKER = "support/analyzeHeadless.bat" if IS_WINDOWS else "support/analyzeHeadless"

JDK_DIR = _resolve_tool_dir("jdk", UTILITIES_ROOT / "bin" / "jdk", JAVA_MARKER)
GHIDRA_DIR = _resolve_tool_dir("ghidra", UTILITIES_ROOT / "bin" / "ghidra", ANALYZE_HEADLESS_MARKER)
ANALYZE_HEADLESS = GHIDRA_DIR / ANALYZE_HEADLESS_MARKER
GHIDRA_SCRIPTS_DIR = (
    Path(__file__).resolve().parent / "ghidra_scripts"
    if (Path(__file__).resolve().parent / "ghidra_scripts").exists()
    else PIPELINE_ROOT / "scripts" / "ghidra_scripts"
)


def parse_va(val: Any) -> int:
    s = str(val).strip()
    return int(s, 16) if s.lower().startswith("0x") else int(s, 10)


def build_manifest_tsv(
    symbols_path: Path | None,
    out_tsv: Path,
    exports_dump_dir: Path | None = None,
    transfer_json_path: Path | None = None,
) -> dict[str, int]:
    """Generate `ghidra_apply_manifest.tsv` for `ApplyTypesAndRedump.java`."""
    lines: list[str] = ["# KIND\tVA\tNAME\tCCONV_OR_TYPE\tSIGNATURE"]
    counts = {"funcs": 0, "globals": 0, "singletons": 0, "sigs": 0}

    # Optional companion DLL signatures (e.g. acknex_dll_dump matched via acknex_transfer.json)
    dll_sigs_by_name: dict[str, tuple[str, str]] = {}
    if exports_dump_dir and (exports_dump_dir / "functions_index.json").exists():
        fn_idx = json.loads((exports_dump_dir / "functions_index.json").read_text(encoding="utf-8"))
        for item in fn_idx:
            nm = item.get("name", "")
            cc = item.get("calling_convention", "")
            sig = item.get("signature", "")
            if nm and sig and "undefined" not in sig:
                dll_sigs_by_name[nm.lower()] = (cc, sig)

    transferred_sigs: dict[int, tuple[str, str]] = {}
    if transfer_json_path and transfer_json_path.exists():
        t_data = json.loads(transfer_json_path.read_text(encoding="utf-8"))
        for va_s, t_name in t_data.get("functions", {}).items():
            short = str(t_name).split("::")[-1].lower()
            if short in dll_sigs_by_name:
                transferred_sigs[parse_va(va_s)] = dll_sigs_by_name[short]

    if symbols_path and symbols_path.exists():
        sym = json.loads(symbols_path.read_text(encoding="utf-8"))
        singletons = sym.get("singletons", {})

        for va_s, info in sorted(singletons.items()):
            va = parse_va(va_s)
            cls_name = info.get("name", "") if isinstance(info, dict) else str(info)
            if cls_name:
                lines.append(f"SINGLETON\t0x{va:08x}\t{cls_name}\t\t")
                counts["singletons"] += 1

        for va_s, entry in sorted(sym.get("functions", {}).items()):
            va = parse_va(va_s)
            if isinstance(entry, dict):
                name = str(entry.get("name") or "")
                cconv = str(entry.get("calling_convention") or "")
                c_sig = str(entry.get("signature") or "")
            else:
                name = str(entry)
                cconv = ""
                c_sig = ""
            if not name or name.startswith(("FUN_", "func_")):
                continue
            if not c_sig and va in transferred_sigs:
                t_cc, t_sig = transferred_sigs[va]
                if not cconv and t_cc in ("__cdecl", "__stdcall", "__thiscall"):
                    cconv = t_cc
                c_sig = t_sig
                counts["sigs"] += 1
            elif c_sig:
                counts["sigs"] += 1
            lines.append(f"FUNC\t0x{va:08x}\t{name}\t{cconv}\t{c_sig}")
            counts["funcs"] += 1

        for va_s, g_entry in sorted(sym.get("globals", {}).items()):
            va = parse_va(va_s)
            if isinstance(g_entry, dict):
                g_name = str(g_entry.get("name") or "")
                g_type = str(g_entry.get("type") or "")
            else:
                g_name = str(g_entry)
                g_type = ""
            if not g_name or "_unk_" in g_name or "_off_" in g_name:
                continue
            lines.append(f"GLOBAL\t0x{va:08x}\t{g_name}\t{g_type}\t")
            counts["globals"] += 1

    out_tsv.write_text("\n".join(lines) + "\n", encoding="utf-8")
    return counts


def run_type_feedback_redump(
    binary_path: Path,
    output_dir: Path,
    symbols_path: Path | None = None,
    headers: list[Path] | None = None,
    exports_dump: Path | None = None,
    transfer_json: Path | None = None,
    timeout_per_file: int = 600,
    max_cpu: int = 4,
    keep_project: bool = True,
    processor: str | None = None,
) -> int:
    binary_path = binary_path.resolve()
    if not binary_path.exists():
        print(f"[ERROR] Target binary not found: {binary_path}", file=sys.stderr)
        return 1
    if not ANALYZE_HEADLESS.exists():
        print(f"[ERROR] Ghidra analyzeHeadless not found: {ANALYZE_HEADLESS}", file=sys.stderr)
        return 1

    output_dir = output_dir.resolve()
    output_dir.mkdir(parents=True, exist_ok=True)

    manifest_path = output_dir / "ghidra_apply_manifest.tsv"
    m_counts = build_manifest_tsv(symbols_path, manifest_path, exports_dump, transfer_json)
    print(f"[TypeFeedback] Manifest -> {manifest_path.name} ({m_counts})")

    resolved_headers = [str(h.resolve()) for h in (headers or []) if h.exists()]
    semicolon_headers = ";".join(resolved_headers)

    env = os.environ.copy()
    java_exe = JDK_DIR / JAVA_MARKER
    if java_exe.exists():
        env["JAVA_HOME"] = str(JDK_DIR)
        env["PATH"] = f"{JDK_DIR / 'bin'}{os.pathsep}{env.get('PATH', '')}"
    elif not env.get("JAVA_HOME"):
        sys_java = shutil.which("java")
        if sys_java:
            env["JAVA_HOME"] = str(Path(sys_java).resolve().parent.parent)
    env["GHIDRA_INSTALL_DIR"] = str(GHIDRA_DIR)

    if keep_project:
        proj_parent = output_dir / "ghidra_project"
        proj_parent.mkdir(parents=True, exist_ok=True)
        temp_ctx = None
    else:
        temp_ctx = tempfile.TemporaryDirectory(prefix="ghidra_tf_proj_")
        proj_parent = Path(temp_ctx.name)

    proj_name = f"mod_{binary_path.stem}"
    gpr_file = proj_parent / f"{proj_name}.gpr"
    log_file = output_dir / "ghidra_headless.log"
    script_log_file = output_dir / "ghidra_script.log"

    if gpr_file.exists():
        print(f"[TypeFeedback] Reusing existing Ghidra project: {gpr_file}")
        cmd = [
            str(ANALYZE_HEADLESS),
            str(proj_parent),
            proj_name,
            "-process",
            binary_path.name,
            "-noanalysis",
        ]
    else:
        print(f"[TypeFeedback] Importing and analyzing into Ghidra project: {gpr_file}")
        cmd = [
            str(ANALYZE_HEADLESS),
            str(proj_parent),
            proj_name,
            "-import",
            str(binary_path),
            "-overwrite",
            "-analysisTimeoutPerFile",
            str(timeout_per_file),
        ]
        if processor:
            cmd.extend(["-processor", processor])

    cmd.extend([
        "-max-cpu",
        str(max_cpu),
        "-scriptPath",
        str(GHIDRA_SCRIPTS_DIR),
        "-postScript",
        "ApplyTypesAndRedump.java",
        str(output_dir),
        str(manifest_path),
        semicolon_headers,
        "-log",
        str(log_file),
        "-scriptlog",
        str(script_log_file),
    ])
    if not keep_project:
        cmd.append("-deleteProject")

    # Clean stale macro raw_c_cache so macro_decompiler parses the fresh typed C bodies
    raw_cache = output_dir / "macro" / ".raw_c_cache"
    if raw_cache.exists():
        shutil.rmtree(raw_cache, ignore_errors=True)

    t0 = time.time()
    try:
        proc = subprocess.run(cmd, env=env, check=False)
        elapsed = time.time() - t0
        print(f"[TypeFeedback] Ghidra finished in {elapsed:.1f}s (exit={proc.returncode})")
        return proc.returncode
    finally:
        if temp_ctx is not None:
            shutil.rmtree(proj_parent, ignore_errors=True)


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Push verified C headers and symbols.json back into Ghidra 12.2 and re-decompile."
    )
    parser.add_argument("binary", type=Path, help="Target binary path (.exe / .dll)")
    parser.add_argument("-o", "--output-dir", type=Path, required=True, help="Target ghidra_dump directory")
    parser.add_argument("--symbols", type=Path, default=None, help="Path to macro/symbols.json")
    parser.add_argument("--headers", type=str, default="", help="Semicolon-separated C header paths")
    parser.add_argument("--exports-dump", type=Path, default=None, help="Optional companion DLL dump dir")
    parser.add_argument("--transfer-json", type=Path, default=None, help="Optional cross-binary transfer JSON")
    parser.add_argument("--timeout", type=int, default=600, help="Timeout per file (seconds)")
    parser.add_argument("--max-cpu", type=int, default=4, help="Max CPU cores")
    parser.add_argument("--no-keep-project", action="store_true", help="Delete ghidra_project after running")
    parser.add_argument("--processor", type=str, default=None, help="Optional processor override")
    args = parser.parse_args()

    hdr_list = [Path(p.strip()) for p in args.headers.split(";") if p.strip()]
    return run_type_feedback_redump(
        binary_path=args.binary,
        output_dir=args.output_dir,
        symbols_path=args.symbols,
        headers=hdr_list,
        exports_dump=args.exports_dump,
        transfer_json=args.transfer_json,
        timeout_per_file=args.timeout,
        max_cpu=args.max_cpu,
        keep_project=not args.no_keep_project,
        processor=args.processor,
    )


if __name__ == "__main__":
    sys.exit(main())
