#!/usr/bin/env python3
"""
Turnkey Headless Ghidra Binary Analyzer Wrapper
===============================================
Accepts a target executable or DLL path, creates a temporary Ghidra project
database, runs full auto-analysis, and invokes DumpBinaryAnalysis.java to dump:
  1. Decompiled C functions (individual .c files + combined all_functions.c)
  2. Function index (functions_index.md & functions_index.json)
  3. String Cross-References / XREFs (strings_xrefs.md & strings_xrefs.json)
  4. Import Address Table (IAT) callers (iat_callers.md & iat_callers.json)
  5. High-level binary summary (SUMMARY.md)

Usage:
  python scripts/ghidra_headless_analyze.py <path/to/binary.exe> [-o <output_dir>] [--timeout 600] [--keep-project]
"""

import argparse
import os
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path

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


def run_headless_analysis(
    binary_path: Path,
    output_dir: Path,
    timeout_per_file: int = 600,
    max_cpu: int = 4,
    keep_project: bool = False,
    processor: str | None = None,
) -> int:
    binary_path = binary_path.resolve()
    if not binary_path.exists():
        print(f"[ERROR] Target binary does not exist: {binary_path}", file=sys.stderr)
        return 1

    if not ANALYZE_HEADLESS.exists():
        print(f"[ERROR] Ghidra analyzeHeadless not found at: {ANALYZE_HEADLESS}", file=sys.stderr)
        return 1

    output_dir = output_dir.resolve()
    output_dir.mkdir(parents=True, exist_ok=True)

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
        temp_ctx = tempfile.TemporaryDirectory(prefix="ghidra_proj_")
        proj_parent = Path(temp_ctx.name)

    proj_name = f"mod_{binary_path.stem}"
    log_file = output_dir / "ghidra_headless.log"
    script_log_file = output_dir / "ghidra_script.log"

    cmd = [
        str(ANALYZE_HEADLESS),
        str(proj_parent),
        proj_name,
        "-import",
        str(binary_path),
        "-overwrite",
        "-scriptPath",
        str(GHIDRA_SCRIPTS_DIR),
        "-postScript",
        "DumpBinaryAnalysis.java",
        str(output_dir),
        "-analysisTimeoutPerFile",
        str(timeout_per_file),
        "-max-cpu",
        str(max_cpu),
        "-log",
        str(log_file),
        "-scriptlog",
        str(script_log_file),
    ]

    if processor:
        cmd.extend(["-processor", processor])

    if not keep_project:
        cmd.append("-deleteProject")

    print("=" * 72)
    print(f"[Ghidra Headless] Target Binary : {binary_path}")
    print(f"[Ghidra Headless] Output Folder : {output_dir}")
    print(f"[Ghidra Headless] JDK Home      : {env.get('JAVA_HOME', 'system')}")
    print("=" * 72)

    start_time = time.time()
    try:
        proc = subprocess.run(cmd, env=env, check=False)
        elapsed = time.time() - start_time
        print("=" * 72)
        print(f"[Ghidra Headless] Finished in {elapsed:.1f}s (exit code: {proc.returncode})")

        summary_path = output_dir / "SUMMARY.md"
        if summary_path.exists():
            print(f"[Ghidra Headless] Summary Report: {summary_path}")
            print(f"[Ghidra Headless] Function Index: {output_dir / 'functions_index.md'}")
            print(f"[Ghidra Headless] All Decompiled: {output_dir / 'all_functions.c'}")
            print(f"[Ghidra Headless] String XREFs  : {output_dir / 'strings_xrefs.md'}")
            print(f"[Ghidra Headless] IAT Callers   : {output_dir / 'iat_callers.md'}")
            script_dir = Path(__file__).resolve().parent
            macro_script = (
                script_dir / "macro_decompiler.py"
                if (script_dir / "macro_decompiler.py").exists()
                else PIPELINE_ROOT / "scripts" / "macro_decompiler.py"
            )
            if macro_script.exists():
                print("[Ghidra Headless] Running Macro Decompiler & Semantic Enricher...")
                subprocess.run([sys.executable, str(macro_script), str(output_dir)], check=False)
            mr_script = (
                script_dir / "mod_readiness_builder.py"
                if (script_dir / "mod_readiness_builder.py").exists()
                else PIPELINE_ROOT / "scripts" / "mod_readiness_builder.py"
            )
            if mr_script.exists():
                print("[Ghidra Headless] Building Layer 4 Mod & Hook Readiness Atlas...")
                subprocess.run([sys.executable, str(mr_script), str(output_dir), "--binary", str(binary_path)], check=False)
        else:
            print(f"[WARNING] SUMMARY.md was not generated. Check logs at: {log_file}", file=sys.stderr)
        print("=" * 72)
        return proc.returncode
    finally:
        if temp_ctx is not None:
            shutil.rmtree(proj_parent, ignore_errors=True)


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Run Headless Ghidra auto-analysis and dump decompiled C, String XREFs, and IAT callers."
    )
    parser.add_argument("binary", type=Path, help="Path to target executable (.exe, .dll, .so, etc.)")
    parser.add_argument(
        "-o",
        "--output-dir",
        type=Path,
        default=None,
        help="Directory to write analysis output (default: ./ghidra_dump_<binary_name>)",
    )
    parser.add_argument(
        "--timeout",
        type=int,
        default=600,
        help="Auto-analysis timeout per file in seconds (default: 600)",
    )
    parser.add_argument(
        "--max-cpu",
        type=int,
        default=4,
        help="Maximum CPU cores for Ghidra analysis (default: 4)",
    )
    parser.add_argument(
        "--keep-project",
        action="store_true",
        default=True,
        help="Preserve the Ghidra project database (.gpr/.rep) inside <output-dir>/ghidra_project (default: enabled for two-way type feedback)",
    )
    parser.add_argument(
        "--no-keep-project",
        action="store_true",
        help="Delete the temporary Ghidra project database after dumping",
    )
    parser.add_argument(
        "--processor",
        type=str,
        default=None,
        help="Optional Ghidra processor language ID override (e.g., x86:LE:32:default)",
    )

    args = parser.parse_args()
    out_dir = args.output_dir or (Path.cwd() / f"ghidra_dump_{args.binary.stem}")
    return run_headless_analysis(
        binary_path=args.binary,
        output_dir=out_dir,
        timeout_per_file=args.timeout,
        max_cpu=args.max_cpu,
        keep_project=not args.no_keep_project,
        processor=args.processor,
    )


if __name__ == "__main__":
    sys.exit(main())
