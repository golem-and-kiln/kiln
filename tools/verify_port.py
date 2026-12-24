#!/usr/bin/env python3
"""Cross-platform port health verifier (1:1 Python mirror of verify_port.ps1)."""

import argparse
import json
import os
import re
import shutil
import struct
import subprocess
import sys
from pathlib import Path

MEDIA_EXTS = {".iso", ".chd", ".z64", ".v64", ".n64", ".bin", ".img"}
MEDIA_SKIP_RE = re.compile(r"(?:seed|pipeline|imgui|cursor)", re.IGNORECASE)
TEST_NAME_RE = re.compile(r"(?:_test(?:\.exe)?$|^test_)", re.IGNORECASE)
CRASH_RE = re.compile(r"(?im)\[(?:CRASH|FATAL)\]|DEVICE_STALL|unhandled exception")
BAD_EXIT_RE = re.compile(r"(?im)exited with code (?!0\b)-?\d+")


def find_clang(golem_root: Path) -> str | None:
    if os.name == "nt":
        cand = golem_root / "toolchain" / "shared" / "llvm-mingw" / "bin" / "clang.exe"
        if cand.is_file():
            return str(cand)
    sys_clang = shutil.which("clang")
    if sys_clang:
        return sys_clang
    for cand in (
        golem_root / "toolchain" / "shared" / "llvm-mingw" / "bin" / "clang",
        Path("/usr/bin/clang"),
    ):
        if cand.is_file():
            return str(cand)
    return None


def find_ctest(golem_root: Path) -> str | None:
    name = "ctest.exe" if os.name == "nt" else "ctest"
    cand = golem_root / "toolchain" / "shared" / "cmake" / "bin" / name
    if cand.is_file():
        return str(cand)
    return shutil.which("ctest")


def inspect_binary_arch(path: Path) -> tuple[bool, str]:
    try:
        with path.open("rb") as f:
            hdr = f.read(64)
            if len(hdr) >= 2 and hdr[:2] == b"MZ":
                if len(hdr) < 0x40:
                    return False, "PE (truncated)"
                pe_off = struct.unpack_from("<I", hdr, 0x3C)[0]
                f.seek(pe_off)
                pe_sig = f.read(6)
                if len(pe_sig) == 6 and pe_sig[:4] == b"PE\x00\x00":
                    mach = struct.unpack_from("<H", pe_sig, 4)[0]
                    if mach == 0x8664:
                        return True, "x64 PE (0x8664)"
                    return False, f"PE 0x{mach:04X}"
                return False, "PE (invalid)"
            if len(hdr) >= 20 and hdr[:4] == b"\x7fELF":
                ei_class = hdr[4]
                e_machine = struct.unpack_from("<H", hdr, 18)[0]
                if ei_class == 2 and e_machine == 0x3E:
                    return True, "x86_64 ELF"
                return False, f"ELF class={ei_class} mach=0x{e_machine:02X}"
    except Exception:
        return False, "read-error"
    return False, "unknown"


def check_executable(port_full: Path) -> dict:
    exe_candidates: list[Path] = []
    for sub in ("out", os.path.join("out", "windows-clang"), os.path.join("out", "linux-clang")):
        p = port_full / sub
        if not p.is_dir():
            continue
        for entry in p.iterdir():
            if not entry.is_file():
                continue
            if TEST_NAME_RE.search(entry.name):
                continue
            if entry.suffix.lower() == ".exe":
                exe_candidates.append(entry)
            elif os.name != "nt" and not entry.suffix and os.access(entry, os.X_OK):
                exe_candidates.append(entry)

    leaked: list[str] = []
    for dir_name in ("out", "releases"):
        d = port_full / dir_name
        if not d.is_dir():
            continue
        for fp in d.rglob("*"):
            if not fp.is_file():
                continue
            if fp.suffix.lower() in MEDIA_EXTS and not MEDIA_SKIP_RE.search(fp.name):
                try:
                    if fp.stat().st_size > 2 * 1024 * 1024:
                        leaked.append(fp.name)
                except OSError:
                    pass

    if leaked:
        names = ", ".join(leaked[:3])
        return {"name": "executable", "status": "FAIL", "detail": f"Large binary/retail media found in out/releases: {names}"}
    if not exe_candidates:
        return {"name": "executable", "status": "WARN", "detail": "No built port executable found under out/"}

    primary = max(exe_candidates, key=lambda x: x.stat().st_size)
    ok, arch_desc = inspect_binary_arch(primary)
    size_mb = round(primary.stat().st_size / (1024 * 1024), 2)
    if ok:
        return {"name": "executable", "status": "PASS", "detail": f"{primary.name} ({arch_desc}, {size_mb} MB), 0 leaked media"}
    return {"name": "executable", "status": "FAIL", "detail": f"{primary.name} has unexpected architecture {arch_desc} (expected x64)"}


def check_guest_layouts(port_full: Path, golem_root: Path) -> dict:
    headers: list[Path] = []
    for sub in ("game", "include"):
        d = port_full / sub
        if d.is_dir():
            headers.extend(sorted(d.rglob("*_layouts.h")))
    if not headers:
        return {"name": "guest_layouts", "status": "WARN", "detail": "No *_layouts.h 32-bit guest layout headers found under game/ or include/"}

    clang = find_clang(golem_root)
    if not clang:
        return {"name": "guest_layouts", "status": "WARN", "detail": f"{len(headers)} *_layouts.h found, but Clang missing"}

    failed: list[str] = []
    for hdr in headers:
        for lang, std in (("c", "-std=gnu99"), ("c++", "-std=c++20")):
            try:
                proc = subprocess.run(
                    [clang, "-x", lang, std, "-Wall", "-Wextra", "-Werror", "-include", str(hdr), "-fsyntax-only", "-"],
                    input="typedef int dummy_tu;\n",
                    text=True,
                    capture_output=True,
                    timeout=15,
                )
            except Exception as exc:
                failed.append(f"{hdr.name} [{std}]: {exc}")
                break
            if proc.returncode != 0:
                first_err = next((ln for ln in proc.stderr.splitlines() if "error:" in ln), proc.stderr.splitlines()[0] if proc.stderr else f"exit {proc.returncode}")
                failed.append(f"{hdr.name} [{std}]: {first_err}")
                break

    if not failed:
        names = ", ".join(h.name for h in headers)
        return {"name": "guest_layouts", "status": "PASS", "detail": f"{len(headers)} header(s) verified C99+C++20: {names}"}
    return {"name": "guest_layouts", "status": "FAIL", "detail": "; ".join(failed)}


def check_unit_tests(port_full: Path, golem_root: Path) -> dict:
    ctest_dir: Path | None = None
    for cand in (os.path.join("out", "windows-clang"), os.path.join("out", "linux-clang"), "out", "build"):
        tf = port_full / cand / "CTestTestfile.cmake"
        if tf.is_file():
            ctest_dir = tf.parent
            break

    ctest = find_ctest(golem_root)
    if ctest_dir and ctest:
        try:
            proc = subprocess.run(
                [ctest, "--output-on-failure", "--timeout", "30"],
                cwd=str(ctest_dir),
                text=True,
                capture_output=True,
                timeout=35,
            )
        except subprocess.TimeoutExpired:
            return {"name": "unit_tests", "status": "FAIL", "detail": f"ctest timed out after 35s in {ctest_dir}"}
        if proc.returncode == 0:
            lines = [ln.strip() for ln in proc.stdout.splitlines() if "tests passed" in ln]
            detail = lines[-1] if lines else "ctest exited 0"
            return {"name": "unit_tests", "status": "PASS", "detail": detail}
        combined = (proc.stdout + "\n" + proc.stderr).splitlines()
        err = next((ln for ln in combined if "Failed" in ln or "error" in ln.lower()), f"exit {proc.returncode}")
        return {"name": "unit_tests", "status": "FAIL", "detail": f"ctest failed (code {proc.returncode}): {err}"}

    test_bins: list[Path] = []
    for sub in ("out", os.path.join("out", "windows-clang"), os.path.join("out", "linux-clang"), "build"):
        d = port_full / sub
        if not d.is_dir():
            continue
        for entry in d.iterdir():
            if not entry.is_file():
                continue
            if not TEST_NAME_RE.search(entry.name):
                continue
            if entry.suffix.lower() == ".exe" and os.name == "nt":
                test_bins.append(entry)
            elif os.name != "nt" and not entry.suffix and os.access(entry, os.X_OK):
                test_bins.append(entry)

    if not test_bins:
        return {"name": "unit_tests", "status": "WARN", "detail": "No CTest suite or runnable unit test binaries found (compile tests via cmake/ninja)"}

    passed = 0
    failed: list[str] = []
    for tbin in test_bins:
        try:
            proc = subprocess.run([str(tbin)], cwd=str(tbin.parent), capture_output=True, timeout=30)
            if proc.returncode == 0:
                passed += 1
            else:
                failed.append(f"{tbin.name} (exit {proc.returncode})")
        except subprocess.TimeoutExpired:
            failed.append(f"{tbin.name} (timeout)")
        except Exception as exc:
            failed.append(f"{tbin.name} ({exc})")

    if not failed:
        return {"name": "unit_tests", "status": "PASS", "detail": f"{passed}/{len(test_bins)} unit test binary(s) passed"}
    return {"name": "unit_tests", "status": "FAIL", "detail": f"{passed}/{len(test_bins)} passed; failed: {', '.join(failed)}"}


def check_port_log(port_full: Path) -> dict:
    log_path = port_full / "userdata" / "port.log"
    if not log_path.is_file():
        return {"name": "port_log", "status": "WARN", "detail": "userdata/port.log not created yet (launch port once to record runtime telemetry)"}
    max_bytes = 262144
    size = log_path.stat().st_size
    with log_path.open("rb") as f:
        if size > max_bytes:
            f.seek(-max_bytes, os.SEEK_END)
        text = f.read().decode("utf-8", errors="replace")
    crashes = len(CRASH_RE.findall(text))
    bad_exits = len(BAD_EXIT_RE.findall(text))
    if crashes > 0 or bad_exits > 0:
        return {"name": "port_log", "status": "FAIL", "detail": f"Detected {crashes} crash/stall marker(s) and {bad_exits} non-zero exit(s) in userdata/port.log"}
    return {"name": "port_log", "status": "PASS", "detail": f"userdata/port.log clean ({round(size / 1024, 1)} KB scanned, 0 crashes/stalls)"}


def main() -> int:
    ap = argparse.ArgumentParser(description="Verify a Kiln PC port directory.")
    ap.add_argument("--port-dir", "-PortDir", required=True, help="Path to pc port/<Game>")
    ap.add_argument("--json", "-Json", action="store_true", help="Output JSON report")
    args = ap.parse_args()

    golem_root = Path(__file__).resolve().parent.parent
    port_full = Path(args.port_dir).resolve()
    if not port_full.exists():
        print(f"Port directory not found: {port_full}", file=sys.stderr)
        return 2

    checks = [
        check_executable(port_full),
        check_guest_layouts(port_full, golem_root),
        check_unit_tests(port_full, golem_root),
        check_port_log(port_full),
    ]
    fail_count = sum(1 for c in checks if c["status"] == "FAIL")
    warn_count = sum(1 for c in checks if c["status"] == "WARN")
    pass_count = sum(1 for c in checks if c["status"] == "PASS")
    overall = "FAIL" if fail_count > 0 else ("WARN" if warn_count > 0 else "PASS")
    summary = f"{overall} ({pass_count} pass, {warn_count} warn, {fail_count} fail)"
    report = {
        "status": overall,
        "summary": summary,
        "port_dir": str(port_full),
        "pass_count": pass_count,
        "warn_count": warn_count,
        "fail_count": fail_count,
        "checks": checks,
    }
    if args.json:
        print(json.dumps(report, indent=2))
    else:
        print(f"[verify_port] {port_full} -> {summary}")
        for c in checks:
            print(f"  [{c['status']}] {c['name']}: {c['detail']}")
    return 1 if fail_count > 0 else 0


if __name__ == "__main__":
    raise SystemExit(main())
