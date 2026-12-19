#!/usr/bin/env python3
"""Shared path discovery, dependency bootstrapping, and splat ASM helpers for decomp_tools."""
from __future__ import annotations

import os
from pathlib import Path
import re
import shutil
import sys


def find_decomp_tools_root() -> Path:
    """Locate the shared decomp_tools directory across Windows, WSL, and legacy paths."""
    env_dir = os.environ.get("DECOMP_TOOLS_DIR")
    if env_dir:
        p = Path(env_dir).resolve()
        if p.is_dir():
            return p

    here = Path(__file__).resolve().parent.parent
    if (here / "m2c").is_dir():
        return here

    for base in (Path.cwd().resolve(), *Path.cwd().resolve().parents):
        cand = base / "utilities" / "decomp_tools"
        if (cand / "m2c").is_dir():
            return cand

    for cand_str in (
        "R:/Decompilation/utilities/decomp_tools",
        "/tmp/work/repos/decomp_tools",
    ):
        cand = Path(cand_str)
        if cand.is_dir():
            return cand

    raise FileNotFoundError("Could not locate shared Decompilation/utilities/decomp_tools directory")


def bootstrap_pydeps(root: Path | None = None) -> Path:
    """Ensure shared pure-Python dependencies (pydeps/) are importable."""
    root = root or find_decomp_tools_root()
    pydeps = root / "pydeps"
    if pydeps.is_dir() and str(pydeps) not in sys.path:
        sys.path.insert(0, str(pydeps))
    return root


def build_pythonpath(extra: list[Path], root: Path | None = None) -> str:
    """Build a PYTHONPATH string prepending tool paths and shared pydeps."""
    root = root or find_decomp_tools_root()
    parts = [str(p) for p in extra]
    pydeps = root / "pydeps"
    if pydeps.is_dir():
        parts.append(str(pydeps))
    existing = os.environ.get("PYTHONPATH", "")
    if existing:
        parts.append(existing)
    return os.pathsep.join(parts)


def find_qemu_client() -> Path | None:
    """Locate R:\\Decompilation\\utilities\\ps2_qemu_toolchain\\ps2_vm_client.py if present."""
    env_util = os.environ.get("DECOMP_UTILITIES")
    if env_util:
        cand = Path(env_util) / "ps2_qemu_toolchain" / "ps2_vm_client.py"
        if cand.is_file():
            return cand

    tools_root = find_decomp_tools_root()
    for base in (
        Path.cwd().resolve(),
        *Path.cwd().resolve().parents,
        tools_root,
        *tools_root.parents,
    ):
        for rel_parent in ("utilities", ".utilities"):
            cand = base / rel_parent / "ps2_qemu_toolchain" / "ps2_vm_client.py"
            if cand.is_file():
                return cand

    for std_str in (
        "R:/Decompilation/utilities/ps2_qemu_toolchain/ps2_vm_client.py",
    ):
        std = Path(std_str)
        if std.is_file():
            return std
    return None


def find_cpp_executable() -> str | None:
    """Find a C preprocessor (gcc or clang) across Linux, WSL, and Windows."""
    for exe in ("gcc", "clang"):
        found = shutil.which(exe)
        if found:
            return found

    if sys.platform == "win32":
        for cand in (
            Path("R:/Decompilation/PC Games/utilities/bin/mingw64/bin/gcc.exe"),
            Path("R:/Decompilation/PC Games/utilities/bin/psx_tools/win-build/gcc-win/bin/gcc.exe"),
        ):
            if cand.is_file():
                return str(cand)
    return None


def clean_splat_asm(text: str, only_funcs: set[str] | None = None, keep_directives: bool = True) -> str:
    """Strip splat macro boilerplate (.include, .set, nonmatching, endlabel) for m2c."""
    out: list[str] = []
    keep = only_funcs is None
    in_func = False
    for raw in text.splitlines():
        s = raw.strip()
        if s.startswith(".include") or s.startswith(".set ") or s.startswith("nonmatching "):
            continue
        if s.startswith("endlabel "):
            if in_func and only_funcs is not None:
                keep = False
            in_func = False
            continue
        if s.startswith("glabel "):
            parts = s.split()
            fn = parts[1] if len(parts) > 1 else ""
            if only_funcs is None or fn in only_funcs:
                keep = True
                in_func = True
                out.append(raw)
            else:
                keep = False
                in_func = False
            continue
        if not in_func and (s.startswith(".section") or s.startswith(".align") or s.startswith(".extern")):
            if keep_directives:
                out.append(raw)
            continue
        if keep:
            out.append(raw)
    return "\n".join(out) + "\n"


def find_func_asm_in_repo(repo_root: Path, func_name: str) -> tuple[Path, str] | None:
    """Search asm/**/*.s for `glabel <func_name>` and return (path, raw_block)."""
    asm_dir = repo_root / "asm"
    if not asm_dir.is_dir():
        return None

    candidates: list[Path] = []
    matchings = asm_dir / "matchings"
    if matchings.is_dir():
        candidates.extend(sorted(matchings.rglob(f"{func_name}.s")))
    candidates.extend(sorted(asm_dir.glob("text*.s")))
    candidates.extend(sorted(p for p in asm_dir.rglob("*.s") if p not in candidates))

    pat = re.compile(rf"^(?:glabel|nonmatching)\s+{re.escape(func_name)}(?:[\s,]|$)")
    glabel_pat = re.compile(rf"^glabel\s+{re.escape(func_name)}(?:\s|$)")

    for path in candidates:
        lines: list[str] = []
        capturing = False
        seen_glabel = False
        try:
            with path.open("r", encoding="utf-8", errors="replace") as fh:
                for line in fh:
                    if not capturing:
                        if glabel_pat.match(line) or pat.match(line):
                            capturing = True
                            if line.startswith("glabel "):
                                seen_glabel = True
                            lines.append(line.rstrip("\r\n"))
                    else:
                        if line.startswith("glabel ") and seen_glabel:
                            break
                        if line.startswith("glabel "):
                            seen_glabel = True
                        lines.append(line.rstrip("\r\n"))
                        if line.startswith(f"endlabel {func_name}"):
                            break
        except OSError:
            continue
        if lines and seen_glabel:
            return path, "\n".join(lines) + "\n"
    return None
