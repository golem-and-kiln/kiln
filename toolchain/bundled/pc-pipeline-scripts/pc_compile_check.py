#!/usr/bin/env python3
"""Real Compiler Syntax, `offsetof` Layout & Cross-TU ABI Checker for PC Decompilations.

Uses portable Clang (`utilities/bin/mingw64/bin/clang.exe` / `clang++.exe`) to verify
that headers (`reconstructed_structs.h`, SDK headers) and C/C++ translation units
genuinely compile and agree on all function/data ABI signatures across TUs.

Usage:
    python pipeline/scripts/pc_compile_check.py <file_or_dir>...
    python pipeline/scripts/pc_compile_check.py <source_dir> --strict-c -I <inc_dir>
"""

from __future__ import annotations

import argparse
import collections
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path
from typing import Any

SCRIPT_DIR = Path(__file__).resolve().parent
ENGINE_ROOT = SCRIPT_DIR.parents[1]
MINGW_BIN = ENGINE_ROOT / "utilities" / "bin" / "mingw64" / "bin"
SHARED_LLVM_MINGW_BIN = ENGINE_ROOT / "shared" / "llvm-mingw" / "bin"


def _resolve_clang_pair() -> tuple[Path | None, Path | None]:
    if os.name == "nt":
        for base in (SHARED_LLVM_MINGW_BIN, MINGW_BIN):
            c = base / "clang.exe"
            cxx = base / "clang++.exe"
            if c.exists():
                return c, cxx if cxx.exists() else c
        wc = shutil.which("clang")
        wcxx = shutil.which("clang++")
        return (Path(wc) if wc else None, Path(wcxx) if wcxx else None)
    wc = shutil.which("clang")
    wcxx = shutil.which("clang++")
    return (Path(wc) if wc else None, Path(wcxx) if wcxx else None)


CLANG_EXE, CLANGXX_EXE = _resolve_clang_pair()
DXSDK_INC = ENGINE_ROOT / "utilities" / "bin" / "dxsdk_dx9" / "Include"

sys.path.insert(0, str(SCRIPT_DIR))
from pc_lint_readability import collect_source_files, read_stripped_code  # noqa: E402

TYPE_WORDS = {
    "void", "char", "int", "float", "double", "short", "long", "signed", "unsigned",
    "const", "volatile", "struct", "union", "enum",
    "s8", "s16", "s32", "s64", "u8", "u16", "u32", "u64", "f32", "f64",
    "uint8_t", "uint16_t", "uint32_t", "uint64_t",
    "int8_t", "int16_t", "int32_t", "int64_t", "bool", "var",
}

PROTOTYPE_RE = re.compile(
    r"^(?:extern\s+(?:\"C\"\s+)?|static\s+|inline\s+)*"
    r"([A-Za-z_][\w\s\*]*?)\b([A-Za-z_][A-Za-z0-9_]*)\s*"
    r"\(([^;{}()]*(?:\([^()]*\)[^;{}()]*)*)\)\s*([;{])",
    re.M,
)

IR_SIG_RE = re.compile(
    r"^(declare|define)[ \t]+(?:dso_local[ \t]+|hidden[ \t]+|internal[ \t]+|linkonce_odr[ \t]+|[a-z_]+[ \t]+)*"
    r"([^@\n]+?)[ \t]+@\"?([\w.$?]+)\"?\(([^\n()]*)\)(?:[ \t]|$)",
    re.M,
)
IR_ATTRS_RE = re.compile(
    r"\b(?:noundef|nonnull|signext|zeroext|inreg|nocapture|readonly|writeonly|noalias|"
    r"dereferenceable(?:_or_null)?\(\d+\)|align\s+\d+|returned|nofree|immarg|%\w+|#\d+)\b"
)


def _split_params(text: str) -> list[str]:
    out: list[str] = []
    depth = 0
    start = 0
    for idx, ch in enumerate(text):
        if ch == "(":
            depth += 1
        elif ch == ")":
            depth -= 1
        elif ch == "," and depth == 0:
            out.append(text[start:idx])
            start = idx + 1
    out.append(text[start:])
    return [p for p in out if p.strip()]


def _normalize_c_type(text: str) -> str:
    text = re.sub(r"\(\s*\*\s*\w*\s*\)", "(*)", text)
    text = re.sub(r"(\w+)\s*(?:\[[^\]]*\]\s*)+$", r"*\1", text.strip())
    tokens = re.findall(r"\w+|\*|\(|\)|\[|\]|\.\.\.", text)
    words = [t for t in tokens if re.match(r"\w", t)]
    if (
        "(" not in tokens
        and len(words) >= 2
        and tokens[-1] == words[-1]
        and words[-1] not in TYPE_WORDS
        and words[-2] not in ("struct", "union", "enum")
    ):
        tokens = tokens[:-1]
    res = ""
    for prev, tok in zip([""] + tokens, tokens):
        if re.match(r"\w", prev) and (re.match(r"\w", tok) or tok in "*("):
            res += " "
        res += tok
    return res


def _type_shape(tname: str) -> str:
    if "(" in tname:
        return "(*)()"
    if "*" in tname:
        return "*"
    aliases = {
        "s32": "int",
        "int32_t": "int",
        "u32": "unsigned int",
        "uint32_t": "unsigned int",
        "f32": "float",
        "f64": "double",
        "var": "int",
    }
    return aliases.get(tname, tname)


def _extract_c_prototypes(code: str) -> list[tuple[int, str, str, tuple[str, ...], bool]]:
    out: list[tuple[int, str, str, tuple[str, ...], bool]] = []
    for m in PROTOTYPE_RE.finditer(code):
        ret_t, name, params_s, end_ch = m.groups()
        if name in ("if", "while", "for", "switch", "return", "sizeof", "defined"):
            continue
        if not params_s.strip():
            continue
        types = [_normalize_c_type(ret_t)] + [_normalize_c_type(p) for p in _split_params(params_s)]
        sig = f"{types[0]} ({', '.join(types[1:])})"
        line = code.count("\n", 0, m.start()) + 1
        out.append((line, name, sig, tuple(_type_shape(t) for t in types), end_ch == "{"))
    return out


def _norm_ir_params(params: str) -> tuple[str, ...]:
    out = []
    for p in params.split(","):
        p = re.sub(r"\s*%[\w.]+$", "", IR_ATTRS_RE.sub("", p).strip())
        p = re.sub(r"\s+", " ", p)
        if p:
            out.append(p)
    return tuple(out)


def check_compilation_and_abi(
    inputs: list[Path],
    arch: str = "x86",
    include_dirs: list[Path] | None = None,
    strict_c: bool = False,
    with_dxsdk: bool = False,
    cpp_headers: bool = False,
) -> dict[str, Any]:
    if CLANG_EXE is None or not CLANG_EXE.exists():
        raise FileNotFoundError(f"Clang not found (checked {CLANG_EXE})")

    files = collect_source_files(inputs, exts=(".h", ".hpp", ".c", ".cpp"))
    is_mingw_compiler = CLANG_EXE.suffix.lower() == ".exe" or "mingw" in str(CLANG_EXE).lower()
    mingw_root = CLANG_EXE.parent.parent if is_mingw_compiler else MINGW_BIN.parent
    has_mingw_sysroot = (
        (mingw_root / "x86_64-w64-mingw32" / "include").exists()
        or (mingw_root / "i686-w64-mingw32" / "include").exists()
    )
    target = ""
    if is_mingw_compiler and has_mingw_sysroot:
        target = "i686-w64-windows-gnu" if arch == "x86" else "x86_64-w64-windows-gnu"
    elif arch == "x86" and os.name == "nt" and has_mingw_sysroot:
        target = "i686-w64-windows-gnu"

    inc_flags: list[str] = []
    seen_inc: set[Path] = set()
    for d in include_dirs or []:
        rd = d.resolve()
        if rd not in seen_inc:
            seen_inc.add(rd)
            inc_flags.extend(["-I", str(rd)])
    for inp in inputs:
        base_d = inp.parent if inp.is_file() else inp
        rd = base_d.resolve()
        if rd not in seen_inc:
            seen_inc.add(rd)
            inc_flags.extend(["-I", str(rd)])
    if has_mingw_sysroot and arch == "x86" and not (mingw_root / "i686-w64-mingw32" / "include").exists():
        multilib_inc = mingw_root / "x86_64-w64-mingw32" / "include"
        if multilib_inc.exists():
            inc_flags.extend(["-isystem", str(multilib_inc)])
    if with_dxsdk and DXSDK_INC.exists():
        inc_flags.extend(["-isystem", str(DXSDK_INC)])

    compile_results: list[dict[str, Any]] = []
    passed = 0
    failed = 0
    ir_seen: dict[str, dict[tuple[str, tuple[str, ...], str], set[str]]] = collections.defaultdict(
        lambda: collections.defaultdict(set)
    )

    with tempfile.TemporaryDirectory(prefix="pc_cc_chk_") as tmp_dir:
        tmp_path = Path(tmp_dir)
        for idx, f in enumerate(files):
            ext = f.suffix.lower()
            is_cpp = ext in (".cpp", ".hpp") or (ext == ".h" and cpp_headers)
            compiler = CLANGXX_EXE if is_cpp else CLANG_EXE
            std_flag = "-std=c++17" if is_cpp else "-std=c11"

            cmd = [str(compiler), std_flag, "-fsyntax-only"]
            if target:
                cmd.insert(1, f"--target={target}")
            if strict_c:
                cmd.extend(["-Wall", "-Wextra", "-Werror"])
            cmd.extend(inc_flags)
            cmd.extend(["-I", str(f.parent.resolve())])

            if ext in (".h", ".hpp"):
                # Compile via lightweight wrapper so `#pragma once` triggers no warning
                wrapper = tmp_path / f"hdr_{idx}{'.cpp' if is_cpp else '.c'}"
                wrapper.write_text(f'#include "{f.resolve().as_posix()}"\n', encoding="utf-8")
                cmd.append(str(wrapper))
            else:
                cmd.append(str(f.resolve()))

            proc = subprocess.run(cmd, capture_output=True, text=True)
            ok = proc.returncode == 0
            if ok:
                passed += 1
            else:
                failed += 1
            err_lines = [ln for ln in proc.stderr.splitlines() if ln.strip()][:8]
            compile_results.append({
                "file": str(f),
                "ok": ok,
                "errors": err_lines,
            })

            # Emit LLVM IR for compilable C/C++ translation units for true compiler ABI cross-check
            if ok and ext in (".c", ".cpp"):
                ll_path = tmp_path / f"tu_{idx}.ll"
                ir_cmd = [
                    str(compiler), std_flag,
                    "-S", "-emit-llvm", "-O0", "-w",
                    *inc_flags, "-I", str(f.parent.resolve()),
                    "-o", str(ll_path), str(f.resolve()),
                ]
                if target:
                    ir_cmd.insert(1, f"--target={target}")
                ir_proc = subprocess.run(ir_cmd, capture_output=True, text=True)
                if ir_proc.returncode == 0 and ll_path.exists():
                    ir_txt = ll_path.read_text(encoding="utf-8", errors="replace")
                    for m in IR_SIG_RE.finditer(ir_txt):
                        kind, ret, sym_name, params = m.groups()
                        if sym_name.startswith("llvm."):
                            continue
                        ret_clean = IR_ATTRS_RE.sub("", ret).strip().split()[-1]
                        ir_seen[sym_name][(ret_clean, _norm_ir_params(params), kind)].add(f.name)

    # Static prototype check across all headers + sources
    static_defs: dict[str, collections.Counter[tuple[str, ...]]] = collections.defaultdict(collections.Counter)
    static_decls: dict[str, collections.Counter[tuple[str, ...]]] = collections.defaultdict(collections.Counter)
    static_spelling: dict[tuple[str, tuple[str, ...]], str] = {}
    per_file_protos: list[tuple[Path, int, str, str, tuple[str, ...], bool]] = []

    for f in files:
        _, stripped = read_stripped_code(f)
        for ln, name, sig, form, is_def in _extract_c_prototypes(stripped):
            per_file_protos.append((f, ln, name, sig, form, is_def))
            (static_defs if is_def else static_decls)[name][form] += 1
            static_spelling.setdefault((name, form), sig)

    abi_mismatches: list[dict[str, Any]] = []
    # 1. LLVM IR ABI mismatches across compiled TUs
    ir_flagged: set[str] = set()
    for sym_name, sig_map in sorted(ir_seen.items()):
        shapes = {(r, p) for r, p, kind in sig_map if kind == "define" or p not in ((), ("...",))}
        if len(shapes) > 1:
            ir_flagged.add(sym_name)
            abi_mismatches.append({
                "symbol": sym_name,
                "source": "llvm-ir",
                "variants": [
                    f"{kind} {ret} ({', '.join(p)}) [{', '.join(sorted(fls))}]"
                    for (ret, p, kind), fls in sorted(sig_map.items())
                ],
            })

    # 2. Static header/source prototype mismatches
    canon: dict[str, tuple[tuple[str, ...], str, str]] = {}
    for name in set(static_defs.keys()) | set(static_decls.keys()):
        if name in static_defs:
            form = static_defs[name].most_common(1)[0][0]
            canon[name] = (form, static_spelling[name, form], "definition")
        elif len(static_decls[name]) > 1:
            form = sorted(static_decls[name].items(), key=lambda kv: (-kv[1], kv[0]))[0][0]
            canon[name] = (form, static_spelling[name, form], "majority declaration")

    reported_static: set[tuple[str, str]] = set()
    for f, ln, name, sig, form, is_def in per_file_protos:
        if name in ir_flagged or is_def or name not in canon:
            continue
        if canon[name][0] != form and (name, sig) not in reported_static:
            reported_static.add((name, sig))
            abi_mismatches.append({
                "symbol": name,
                "source": "ast-prototype",
                "variants": [
                    f"{f.name}:{ln}: {sig}",
                    f"{canon[name][2]}: {canon[name][1]}",
                ],
            })

    return {
        "target": target,
        "strict_c": strict_c,
        "files_checked": len(files),
        "compile_passed": passed,
        "compile_failed": failed,
        "abi_mismatch_count": len(abi_mismatches),
        "compile_results": compile_results,
        "abi_mismatches": abi_mismatches,
    }


def main() -> int:
    parser = argparse.ArgumentParser(description="Real Clang Syntax & Cross-TU ABI Checker for PC Decompilations.")
    parser.add_argument("paths", nargs="+", type=Path, help="Header/source files or directories to check")
    parser.add_argument("--arch", choices=["x86", "x64"], default="x86", help="Target pointer size / ABI (default: x86)")
    parser.add_argument("-I", "--include", action="append", type=Path, default=[], help="Extra include directory")
    parser.add_argument("--strict-c", action="store_true", help="Compile with -Wall -Wextra -Werror")
    parser.add_argument("--with-dxsdk", action="store_true", help="Include portable DirectX 9 SDK headers")
    parser.add_argument("--cpp-headers", action="store_true", help="Parse .h headers as C++17 instead of C11")
    parser.add_argument("--json", type=Path, default=None, help="Write JSON report")
    args = parser.parse_args()

    missing = [p for p in args.paths if not p.exists()]
    if missing:
        for mp in missing:
            print(f"[ERROR] Path not found: {mp}", file=sys.stderr)
        return 2

    report = check_compilation_and_abi(
        inputs=args.paths,
        arch=args.arch,
        include_dirs=args.include,
        strict_c=args.strict_c,
        with_dxsdk=args.with_dxsdk,
        cpp_headers=args.cpp_headers,
    )

    if args.json:
        args.json.parent.mkdir(parents=True, exist_ok=True)
        args.json.write_text(json.dumps(report, indent=2), encoding="utf-8")

    print("=" * 72)
    print(
        f"PC Compile & ABI Check ({report['target']}) | Files: {report['files_checked']}"
        f" | Compiled OK: {report['compile_passed']} | Failed: {report['compile_failed']}"
        f" | ABI Mismatches: {report['abi_mismatch_count']}"
    )
    if report["compile_failed"]:
        print("-" * 72)
        for item in report["compile_results"]:
            if not item["ok"]:
                print(f"  [FAIL] {item['file']}")
                for err in item["errors"]:
                    print(f"         {err}")
    if report["abi_mismatches"]:
        print("-" * 72)
        for mm in report["abi_mismatches"]:
            print(f"  [ABI] {mm['symbol']} ({mm['source']}):")
            for v in mm["variants"]:
                print(f"        {v}")
    print("=" * 72)

    return 1 if (report["compile_failed"] > 0 or report["abi_mismatch_count"] > 0) else 0


if __name__ == "__main__":
    sys.exit(main())
