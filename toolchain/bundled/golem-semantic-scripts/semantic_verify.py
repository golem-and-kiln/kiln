#!/usr/bin/env python3
"""Universal Cross-Console Semantic Verifier & Progress Emitter (`semantic_verify.py`).

Runs native on Windows with zero Linux VM or vintage compiler dependencies across
N64, PS1, and PS2 semantic decompilation repositories:
  1. Validates `config/symbol_addrs.txt` (named vs `func_`/`D_` + quarantined SDK/CRT/libultra/Psy-Q).
  2. Checks studio `.c` files against the 15-rule human readability gate (using local
     `tools/lint_readability.py` if present, or built-in portable rules).
  3. Runs parallel `clang -std=gnu99 -fsyntax-only` across studio `.c` files (`--strict` adds `-Wall -Wextra -Werror`).
  4. Scans `.h` structs/fields (`unkXX`, `padXX`) and source readability debt counters.
  5. Audits semantic overrides (`config/semantic_overrides.json` / `config/overrides.json`) and
     optional shadow-run verification telemetry (`build/semantic_verify_report.json`).
  6. Emits canonical `docs/progress/summary.json` + `docs/progress/badge-*.json` consumed by
     Decomp Observer, and optionally notifies `decomp_observer.py --observer`.
"""
from __future__ import annotations

import argparse
from concurrent.futures import ThreadPoolExecutor
import datetime
import fnmatch
import glob
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
from typing import Any

HUB_ROOT = Path(__file__).resolve().parents[3]
OBSERVER_SCRIPT = HUB_ROOT / "PC Games" / "pipeline" / "scripts" / "decomp_observer.py"
STANDARDS_VERSION = "2026-12-24.1"

PROVENANCE_TAG_RE = re.compile(
    r"\bsrc\s*:\s*(STRING|RTTI|SYMTAB|DWARF|PDB|SDK|SIBLING|RUNTIME|MODDING|REASONED)\b",
    re.I,
)
DIRTY_COMMENT_PATTERNS: tuple[tuple[str, re.Pattern[str]], ...] = (
    (
        "ai-tool-mention",
        re.compile(
            r"\b(?:claude|chatgpt|gpt-?[345o]|openai|anthropic|"
            r"gemini\s+(?:pro|flash|ultra|neon|carbon|1\.5|2\.|3\.)|"
            r"deepseek|copilot|cursor\s+ai|antigravity|windsurf|"
            r"(?:sonnet|opus|haiku)\s*\d|o1-preview|o3-mini)\b",
            re.I,
        ),
    ),
    (
        "local-path",
        re.compile(
            r"(?:[A-Za-z]:\\(?:Users|Golem|Decompilation|AI Coding|applications)\\|"
            r"/(?:run/media|home|Users)/[A-Za-z0-9_.-]+/)"
        ),
    ),
    (
        "email",
        re.compile(r"\b[A-Za-z0-9][A-Za-z0-9._%+-]{0,63}@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b"),
    ),
    (
        "pipeline-meta",
        re.compile(
            r"\b(?:chk_[0-9a-zA-Z]+|checkpoint[_\s-]*#?\d+|"
            r"(?:lifted|generated|authored|converted)\s+by\s+(?:ai|llm|agent|script|bot|m2c|ghidra)|"
            r"(?:batch|wave)[_\s-]*#?\d+\s+(?:lift|pass|decomp))\b",
            re.I,
        ),
    ),
)
GEIGER_PARAM_RE = re.compile(r"\bargument[1-9]\d*\b")
GEIGER_IDENT_RE = re.compile(r"\b(?:argument|value)[1-9]\d*\b")
LOCAL_VOLATILE_RE = re.compile(r"^\s+volatile\s+[A-Za-z_]\w*", re.M)

RULE_FIX_HINTS: dict[str, str] = {
    "ptr-box-wrapper": "Replace pointer-box helper/offset arithmetic with typed struct->field access.",
    "m2c-name": "Rename decompiler/register placeholder to a descriptive semantic identifier.",
    "ghidra-leftover": "Replace Ghidra/Hex-Rays type, macro, or register-input leftover with typed C99.",
    "geiger-shape": "Rework mechanically renamed argumentN/valueN code into real typed names and structs.",
    "auto-func-name": "Replace auto-generated Proc/StepMethod/EvalFloat/VtableN_SlotN name with a real name.",
    "goto-emulation": "Replace flow_block/state-machine emulation with native if/else, for, or while.",
    "raw-mem-addr": "Move raw memory address literal into config/symbol_addrs.txt or a typed header macro.",
    "unresolved-unk": "Name the field/symbol or keep an honest typed TODO slot in the header.",
    "inline-asm": "Keep src/game/ pure C99; move HW/VU0/GTE/RSP intrinsics behind include/hw/ or include/sdk/.",
    "codegen-steering": "Remove #pragma optimize/intrinsic/function, _ReadWriteBarrier, or noinline hacks.",
    "dead-store-suppression": "Replace mass (void) <var>; suppressions with real stack structs and clean logic.",
    "dirty-comment": "Describe what the code does; remove AI/tool names, emails, checkpoint IDs, and local paths.",
    "duplicate-def": "Keep exactly one non-static definition across the repo; declare extern elsewhere.",
    "symbol-collision": "Bind each symbol name to exactly one address in config/symbol_addrs.txt.",
    "shared-type-dup": "Remove duplicate struct definition and #include the canonical shared header instead.",
    "wave-struct-dup": "Consolidate per-wave/per-part duplicate struct into canonical include/types/ header.",
    "unresolved-extern": "Declare/define the canonical symbol from symbol_addrs.txt or asm/, not a phantom extern.",
    "raw-type": "Use fixed-width project typedefs (u8/s8/u16/s16/u32/s32/f32) instead of raw C types.",
    "match-artifact": "Remove matching-decomp dummy/new_var placeholder variables.",
    "local-struct": "Move struct definition into shared include/types/ header instead of a .c file.",
    "offset-cast": "Replace *(T*)(ptr + offset) arithmetic with typed struct->field access.",
    "hw-define": "Move MMIO hardware register #define into include/hw/ header.",
    "pasted-types": "Include shared types header instead of redefining u8/s32/NULL/TRUE/FALSE in .c.",
    "inline-address": "Move hardcoded address cast into config/symbol_addrs.txt or include/hw/ header.",
    "batch-filename": "Rename file by subsystem/feature instead of hex address band or wave number.",
    "part-filename": "Merge numbered _partXX/_chunkXX/_batchXX/_sliceXX file into a feature-named TU.",
    "format-drift": "Run clang-format using the repository .clang-format configuration.",
}

SYMBOL_RE = re.compile(r"^\s*([A-Za-z_.$][A-Za-z0-9_.$]*)\s*=\s*0[xX]([0-9A-Fa-f]+)\s*;(.*)$")
AUTO_FUNC_RE = re.compile(r"^(?:func|sub)_[0-9A-Fa-f]{6,16}$")
AUTO_DATA_RE = re.compile(
    r"^(?:(?:D|jtbl|lbl)_[0-9A-Fa-f]{6,16}|g[A-Za-z0-9_]*_(?:8[01]|0[012])[0-9A-Fa-f]{6})$"
)
HEX_GLOBAL_RE = re.compile(
    r"\bg[A-Za-z0-9_]*_(?:8[01]|0[012])[0-9A-Fa-f]{6}\b|\b(?:D|jtbl|lbl)_[0-9A-Fa-f]{6,16}\b"
)
HEX_FUNC_REF_RE = re.compile(
    r"\b(?:func|sub)_[0-9A-Fa-f]{6,16}\b|"
    r"\b[A-Za-z][A-Za-z0-9]*_[A-Za-z0-9]+_(?:Proc|StepMethod|EvalFloat|Vtable\d+_Slot\d+)(?:_\d+)?\b"
)
PTR_CAST_HELPER_RE = re.compile(
    r"\b[A-Za-z0-9_]*(?:"
    r"S32ToPtr|U32ToPtr|PtrToS32|PtrToU32|IntToPtr|ByteAdd|WordPtrConv|"
    r"_Ref(?:U8|S8|U16|S16|U32|S32|U64|S64|F32|F64|Ptr)|"
    r"_Ptr(?:Opaque|Byte|BytePtr|U8|S8|U16|S16|U32|S32|U64|S64|F32|F64)|"
    r"_OffsetAddr|_MakeOpaque|"
    r"_(?:ptr_to_[su]32(?:_ptr)?|[su]32_to_ptr|addr_to_ptr|void_to_[su]32|"
    r"bytes_to_[su]32_ptr|byte_offset_[A-Za-z0-9_]+|bytes_offset|ptr_offset_[A-Za-z0-9_]+)"
    r")\b|"
    r"\b[a-z]{2,8}_c?view_[A-Z][A-Za-z0-9_]*\s*\(|"
    r"\b[a-z]{2,8}_c?(?:w32|varw|i64|f64|as_vt|stack_addr)\s*\("
)
POLISH_MAX_FILE_LINES = 1800
POLISH_MAX_FILE_BYTES = 95 * 1024
FORBIDDEN_EXPORT_EXTS = {".z64", ".v64", ".n64", ".iso", ".chd", ".bin", ".elf", ".exe", ".dll", ".irx", ".s"}
FUNC_DEF_RE = re.compile(
    r"^(?:(?:static|inline|extern)\s+)*(?:const\s+|volatile\s+)*"
    r"[A-Za-z_][\w \t*]*?\b([A-Za-z_]\w*)\s*\([^;{}]*(?:\([^;{}]*\)[^;{}]*)*\)\s*\{",
    re.M,
)
STRUCT_RE = re.compile(r"(?:typedef\s+)?struct\s+(\w*)\s*\{([^{}]*)\}\s*(\w*)\s*;", re.S)
TOP_LEVEL_STRUCT_RE = re.compile(r"^(typedef\s+)?struct(?:\s+(\w+))?\s*\{([^{}]*)\}\s*(\w*)\s*;", re.M | re.S)
FIELD_DECL_RE = re.compile(r"^\s*(?:const\s+|volatile\s+)*([A-Za-z_]\w*(?:\s*\*+)?)\s+([^;]+);", re.M)
UNKNOWN_FIELD_RE = re.compile(
    r"(?:unk(?:_?[0-9A-Fa-f]+)?(?:_\w*)?|"
    r"(?:field|fval|uval|sval|pval|ptr|word|qword|half|flag|byte)_[0-9A-Fa-f]{2,4})$"
)
PADDING_FIELD_RE = re.compile(r"pad(?:_?[0-9A-Fa-f]+)?(?:_\d+)?$")
COMMENTS_AND_STRINGS_RE = re.compile(
    r"//[^\n]*|/\*.*?\*/|\"(?:\\.|[^\"\\\n])*\"|'(?:\\.|[^'\\\n])*'",
    re.S,
)
MATCH_NOTE_RE = re.compile(r"(?://|/\*)\s*match:")
BATCH_FILENAME_RE = re.compile(r"(?:^|_)band_[0-9a-f]+|(?:^|_)w\d+$", re.I)
PART_FILENAME_RE = re.compile(r"(?:^|_)(?:part|chunk|batch|slice)\d+$", re.I)
WAVE_STRUCT_NAME_RE = re.compile(r"(?:W\d{1,3}(?:$|[A-Z_])|_w\d{1,3}(?:_|$)|Part\d{2,3}(?:$|[A-Z_]))")
TODO_COMMENT_RE = re.compile(r"\b(?:TODO|FIXME)\b", re.I)

SDK_QUARANTINE_MARKERS = (
    "sdk_quarantined",
    "crt_quarantined",
    "masked_sdk",
    "klib",
    "sdk_1.6",
    "sdk_2.2",
    "sdk_2.5",
    "sdk_ico",
    "libultra",
    "psyq",
    "sce",
)

ENGINE_QUARANTINE_MARKERS = (
    "engine_quarantined",
    "middleware_quarantined",
)

SYM_SIZE_RE = re.compile(r"\bsize:(0x[0-9A-Fa-f]+|\d+)", re.I)

RAW_MEM_ADDR_ALLOW = {"0x80000000", "0x80008000"}

ANTI_CHEAT_RULES = {
    "ptr-box-wrapper": re.compile(
        r"\b[A-Za-z0-9_]*_Ref(?:U8|S8|U16|S16|U32|S32|U64|S64|F32|F64|Ptr)\s*\(|"
        r"\b[A-Za-z0-9_]*_Ptr(?:Opaque|Byte|BytePtr|U8|S8|U16|S16|U32|S32|U64|S64|F32|F64)\s*\(|"
        r"\b[A-Za-z0-9_]*_(?:OffsetAddr|MakeOpaque|S32ToPtr|U32ToPtr|PtrToS32|PtrToU32|IntToPtr|ByteAdd|WordPtrConv)\s*\(|"
        r"\b[A-Za-z0-9_]*_(?:ptr_to_[su]32(?:_ptr)?|[su]32_to_ptr|addr_to_ptr|void_to_[su]32|"
        r"bytes_to_[su]32_ptr|byte_offset_[A-Za-z0-9_]+|bytes_offset|ptr_offset_[A-Za-z0-9_]+)\s*\(|"
        r"\b(?:READ|WRITE)_(?:U|S|F)(?:8|16|32|64)\s*\(\s*[^,)]*\+|"
        r"\(\s*uintptr_t\s*\)\s*(?:\([^()]*\)|[A-Za-z_]\w*)\s*\+\s*(?:0x[0-9A-Fa-f]+|\d+)|"
        r"\b[a-z]{2,8}_c?view_[A-Z][A-Za-z0-9_]*\s*\(|"
        r"\b[a-z]{2,8}_c?(?:w32|varw|i64|f64|as_vt|stack_addr)\s*\("
    ),
    "m2c-name": re.compile(
        r"(?<![.>])\b(?:"
        r"p_arg_\d+|arg_?\d+|param_[1-9]\d*|"
        r"[ui]?Var\d+|p[cuif]Var\d+|"
        r"local_(?:res)?(?:[0-9][0-9A-Fa-f]*|[a-fA-F][0-9][0-9A-Fa-f]*)|"
        r"local_slot_[0-9A-Fa-f]{1,4}|frame_sp|sp_slot_[0-9A-Fa-f]{1,4}|"
        r"(?:saved_val|acc_val|cur_val|next_val|cur_arg|f_tmp|f_acc|step_val)_[0-9]+|"
        r"temp_\w+|var_\w+|phi_\w+|sp[0-9A-F]{1,3}|saved_reg_\w+|"
        r"(?:tmp|loc|reg)_(?:v[01]|a[0-3]|t[0-9]|s[0-8]|k[01]|at|gp|sp|fp|ra|lo|hi|f(?:[0-9]|[12][0-9]|3[01])|r\d+|\d+)(?:_\d+)?|"
        r"stk_[0-9A-Fa-f]{1,4}"
        r")\b"
    ),
    "auto-func-name": re.compile(
        r"\b[A-Za-z][A-Za-z0-9]*_[A-Za-z0-9]+_(?:Proc|StepMethod|EvalFloat|Vtable\d+_Slot\d+)(?:_\d+)?\b"
    ),
    "goto-emulation": re.compile(
        r"\bflow_block\b|\bflow_jump\b|"
        r"\bwhile\s*\(\s*(?:1|true)\s*\)\s*\{\s*switch\s*\(\s*(?:state|block|pc|label|flow_block|cfg_state)\b"
    ),
    "raw-mem-addr": re.compile(
        r"\b0x(?:80[0-7][0-9A-Fa-f]{5}|81[0-7][0-9A-Fa-f]{5})[UuLl]*\b"
    ),
    "unresolved-unk": re.compile(
        r"\bunk(?:_?[0-9A-Fa-f]{1,8})(?:_\w*)?\b"
    ),
    "ghidra-leftover": re.compile(
        r"\b(?:"
        r"undefined[1248]?|"
        r"(?:CONCAT|SUB|ZEXT|SEXT|CARRY|SCARRY|SBORROW)\d+|"
        r"in_(?:EAX|ECX|EDX|EBX|ESI|EDI|ESP|EBP|RAX|RCX|RDX|RBX|RSI|RDI|R8|R9|R10|R11|ST0|"
        r"v[01]|a[0-3]|t[0-9]|s[0-8]|ra|gp|sp|fp)"
        r")\b"
    ),
    "inline-asm": re.compile(r"\b(?:__asm__|__asm|_asm)\b|\basm\s+(?:volatile\s*)?\("),
    "codegen-steering": re.compile(
        r"^\s*#\s*pragma\s+(?:optimize|intrinsic|function)\b|"
        r"\b_ReadWriteBarrier\s*\(|"
        r"\b__declspec\s*\(\s*noinline\s*\)",
        re.M,
    ),
}

BUILTIN_READABILITY_RULES = {
    **ANTI_CHEAT_RULES,
    "raw-type": re.compile(r"\b(unsigned|signed\s+char|short|long)\b"),
    "match-artifact": re.compile(r"\b(?:new_var|dummy)\w*\b"),
    "local-struct": re.compile(r"\btypedef\s+struct\b|^\s*struct\s+\w*\s*\{", re.M),
    "offset-cast": re.compile(
        r"\*\s*\(\s*[\w ]+\*+\s*\)\s*\(\s*(?:\(\s*(?:char|u8|s8)\s*\*\s*\)\s*)?\w+\s*\+\s*(?:0x[0-9A-Fa-f]+|\d+)\s*\)"
    ),
    "hw-define": re.compile(
        r"^#define\s+\w+\s+\(\s*\*\s*\(\s*(?:volatile\s+)?[\w ]+\*\s*\)\s*0x(?:1|A|B)[0-9A-Fa-f]{7}\s*\)",
        re.M,
    ),
    "pasted-types": re.compile(
        r"^typedef\s+[a-z ]+\s+[usf](?:8|16|32|64)\s*;|^#define\s+(?:NULL|TRUE|FALSE)\b",
        re.M,
    ),
    "inline-address": re.compile(
        r"\(\s*(?:const\s+|volatile\s+)*[\w ]+?\s*\*+\s*\)\s*(0x[0-9A-Fa-f]{7,8})\b|\b(0x7000[0-9A-Fa-f]{4})\b"
    ),
}

SDK_SUBDIR_NAMES = {"sce", "libultra", "psyq", "lib", "sdk", "crt", "rsp"}

STD_CRT_SYMS = {
    "memcpy", "memset", "memmove", "memcmp", "strlen", "strcpy", "strncpy", "strcmp", "strncmp",
    "strcat", "strncat", "strchr", "strrchr", "strstr", "sprintf", "snprintf", "vsprintf", "vsnprintf",
    "printf", "fprintf", "sscanf", "atoi", "atof", "strtol", "strtoul", "malloc", "calloc", "realloc", "free",
    "abs", "labs", "llabs", "rand", "srand", "qsort", "bsearch",
    "sin", "sinf", "cos", "cosf", "tan", "tanf", "asin", "asinf", "acos", "acosf", "atan", "atanf",
    "atan2", "atan2f", "sqrt", "sqrtf", "fabs", "fabsf", "floor", "floorf", "ceil", "ceilf",
    "fmod", "fmodf", "pow", "powf", "exp", "expf", "log", "logf", "round", "roundf", "trunc", "truncf",
    "ldexp", "ldexpf", "frexp", "frexpf", "modf", "modff", "isnan", "isinf", "isfinite",
    "_chkstk", "__chkstk", "__chkstk_ms", "___chkstk_ms", "__main", "__stack_chk_fail", "__stack_chk_guard",
    "time", "localtime", "gmtime", "mktime", "strftime", "difftime", "_itoa", "_ultoa", "_stricmp", "_strnicmp", "_strupr", "_strlwr", "_strdup",
    "strtok", "ctime", "fileno", "_fileno", "_findfirst", "_findnext", "_findclose", "_getcwd", "_mkdir", "_chdir", "_access", "_unlink", "_rmdir",
    "_open", "_close", "_read", "_write", "_lseek",
}


def is_allowed_runtime_sym(sym: str) -> bool:
    return sym in STD_CRT_SYMS or sym.startswith(("__", "_imp_"))


def find_clang() -> str | None:
    found = shutil.which("clang")
    if found:
        return found
    winget = Path(os.environ.get("LOCALAPPDATA", "")) / "Microsoft" / "WinGet" / "Packages"
    candidates = [
        str(Path(__file__).resolve().parents[2] / "shared" / "llvm-mingw" / "bin" / "clang.exe"),
        *glob.glob(str(winget / "*" / "mingw64" / "bin" / "clang.exe")),
        r"R:\.application\Antigravity\Data\AppData\Local\Microsoft\WinGet\Packages\BrechtSanders.WinLibs.POSIX.UCRT.LLVM_Microsoft.Winget.Source_8wekyb3d8bbwe\mingw64\bin\clang.exe",
        str(HUB_ROOT / "PC Games" / "utilities" / "bin" / "llvm-mingw" / "bin" / "clang.exe"),
        r"C:\Program Files\LLVM\bin\clang.exe",
    ]
    for cand in candidates:
        if cand and os.path.isfile(cand):
            return cand
    return None


def find_llvm_nm(clang_exe: str | None) -> str | None:
    if clang_exe:
        cdir = Path(clang_exe).parent
        for name in ("llvm-nm.exe", "llvm-nm"):
            cand = cdir / name
            if cand.is_file():
                return str(cand)
    return shutil.which("llvm-nm") or shutil.which("nm")


def pct(part: int | float, whole: int | float) -> float:
    return min(100.0, max(0.0, 100.0 * part / whole)) if whole else 0.0


def badge_json(label: str, value: float) -> dict[str, Any]:
    r = round(value, 1)
    color = (
        "red" if r < 25
        else "orange" if r < 50
        else "yellow" if r < 75
        else "yellowgreen" if r < 100
        else "brightgreen"
    )
    return {"schemaVersion": 1, "label": label, "message": f"{r:.1f}%", "color": color}


def blank_comments_and_strings(text: str) -> str:
    return COMMENTS_AND_STRINGS_RE.sub(lambda m: re.sub(r"[^\n]", " ", m.group()), text)


def load_json_if(path: Path) -> dict[str, Any]:
    if not path.is_file():
        return {}
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
        return data if isinstance(data, dict) else {}
    except Exception:
        return {}


def detect_platform(repo: Path, explicit: str | None) -> str:
    if explicit:
        return explicit.lower()
    cfg = load_json_if(repo / "config" / "decomp_mode.json")
    if cfg.get("platform"):
        return str(cfg["platform"]).lower()
    s = str(repo).lower()
    if "nintedo 64" in s or "nintendo 64" in s or (repo / "docs" / "rom_inspect.json").is_file():
        return "n64"
    if "playstation 1" in s or (repo / "docs" / "ps1_inspect.json").is_file() or (repo / "src" / "psyq").is_dir():
        return "ps1"
    return "ps2"


def detect_mode_and_verify(repo: Path, platform: str) -> tuple[str, str]:
    cfg = load_json_if(repo / "config" / "decomp_mode.json")
    mode = str(cfg.get("mode", "semantic")).lower()
    if cfg.get("verify_label"):
        return mode, str(cfg["verify_label"])
    if platform == "ps1":
        return mode, "Semantic C99 + PsyCross"
    return mode, "Semantic C99 + Oracle"


def parse_symbol_addrs(sym_path: Path) -> dict[str, Any]:
    func_addr_to_name: dict[int, str] = {}
    data_addr_to_name: dict[int, str] = {}
    sdk_addrs: set[int] = set()
    engine_addrs: set[int] = set()
    func_names: set[str] = set()
    sdk_names: set[str] = set()
    engine_names: set[str] = set()
    func_sizes: dict[int, int] = {}
    all_names: set[str] = set()
    name_to_addrs: dict[str, set[int]] = {}
    provenance_by_source: dict[str, int] = {}
    tagged_symbols = 0
    untagged_named_symbols = 0
    if not sym_path.is_file():
        return {
            "func_addr_to_name": func_addr_to_name,
            "data_addr_to_name": data_addr_to_name,
            "sdk_addrs": sdk_addrs,
            "engine_addrs": engine_addrs,
            "func_names": func_names,
            "sdk_names": sdk_names,
            "engine_names": engine_names,
            "func_sizes": func_sizes,
            "all_names": all_names,
            "name_collisions": [],
            "provenance": {
                "tagged_symbols": 0,
                "untagged_named_symbols": 0,
                "by_source": {},
            },
        }

    raw_lines = sym_path.read_text(encoding="utf-8", errors="replace").splitlines()
    has_game_section = any(ln.strip().lower().startswith("// game:") for ln in raw_lines)
    before_game = has_game_section
    for raw in raw_lines:
        trimmed = raw.strip()
        if trimmed.lower().startswith("// game:"):
            before_game = False
            continue
        m = SYMBOL_RE.match(raw)
        if not m:
            continue
        name = m.group(1)
        all_names.add(name)
        addr = int(m.group(2), 16)
        name_to_addrs.setdefault(name, set()).add(addr)
        rest = m.group(3)
        low_rest = rest.lower()
        is_named_sym = not AUTO_FUNC_RE.match(name) and not AUTO_DATA_RE.match(name)
        if is_named_sym:
            pm = PROVENANCE_TAG_RE.search(rest)
            if pm:
                tag = pm.group(1).upper()
                provenance_by_source[tag] = provenance_by_source.get(tag, 0) + 1
                tagged_symbols += 1
            else:
                untagged_named_symbols += 1
        sm = SYM_SIZE_RE.search(rest)
        if sm:
            try:
                func_sizes[addr] = int(sm.group(1), 0)
            except ValueError:
                pass
        is_engine = any(tok in low_rest for tok in ENGINE_QUARANTINE_MARKERS)
        is_sdk = (not is_engine) and (
            any(tok in low_rest for tok in SDK_QUARANTINE_MARKERS)
            or (
                before_game and "type:func" in low_rest and not AUTO_FUNC_RE.match(name) and "unstripped" not in low_rest
            )
        )
        if is_engine:
            engine_addrs.add(addr)
        elif is_sdk:
            sdk_addrs.add(addr)
        if "type:func" in low_rest:
            func_addr_to_name[addr] = name
            func_names.add(name)
            if is_engine:
                engine_names.add(name)
            elif is_sdk:
                sdk_names.add(name)
        elif "type:data" in low_rest or not rest.strip() or rest.strip().startswith("//"):
            data_addr_to_name[addr] = name

    name_collisions = [
        (name, sorted(addrs))
        for name, addrs in sorted(name_to_addrs.items())
        if len(addrs) > 1
    ]

    return {
        "func_addr_to_name": func_addr_to_name,
        "data_addr_to_name": data_addr_to_name,
        "sdk_addrs": sdk_addrs,
        "engine_addrs": engine_addrs,
        "func_names": func_names,
        "sdk_names": sdk_names,
        "engine_names": engine_names,
        "func_sizes": func_sizes,
        "all_names": all_names,
        "name_collisions": name_collisions,
        "provenance": {
            "tagged_symbols": tagged_symbols,
            "untagged_named_symbols": untagged_named_symbols,
            "by_source": dict(sorted(provenance_by_source.items())),
        },
    }


def collect_source_files(repo: Path) -> tuple[list[Path], list[Path], list[Path]]:
    """Return (studio_c_files, sdk_c_files, studio_h_files)."""
    src_root = repo / "src"
    game_dir = src_root / "game"
    studio_c: list[Path] = []
    sdk_c: list[Path] = []
    studio_h: list[Path] = []

    if game_dir.is_dir():
        studio_c = sorted(game_dir.rglob("*.c"))
        studio_h.extend(sorted(game_dir.rglob("*.h")))
    elif src_root.is_dir():
        for c_path in sorted(src_root.rglob("*.c")):
            rel_parts = {p.lower() for p in c_path.relative_to(src_root).parts[:-1]}
            if rel_parts & SDK_SUBDIR_NAMES:
                sdk_c.append(c_path)
            else:
                studio_c.append(c_path)
        for h_path in sorted(src_root.rglob("*.h")):
            rel_parts = {p.lower() for p in h_path.relative_to(src_root).parts[:-1]}
            if not (rel_parts & SDK_SUBDIR_NAMES):
                studio_h.append(h_path)

    if src_root.is_dir() and game_dir.is_dir():
        for sd in sorted(src_root.iterdir()):
            if sd.is_dir() and sd.name.lower() in SDK_SUBDIR_NAMES:
                sdk_c.extend(sorted(sd.rglob("*.c")))

    inc_dir = repo / "include"
    if inc_dir.is_dir():
        studio_h.extend(sorted(inc_dir.rglob("*.h")))

    seen: set[Path] = set()
    uniq_h: list[Path] = []
    for hp in studio_h:
        if hp.name in ("common.h", "macro.inc") or hp in seen:
            continue
        seen.add(hp)
        uniq_h.append(hp)

    return studio_c, sdk_c, uniq_h


def _iter_rule_findings(
    code: str,
    rules: dict[str, re.Pattern[str]],
    noted: set[int] | None = None,
) -> list[tuple[int, str, str]]:
    out: list[tuple[int, str, str]] = []
    for rule, pat in rules.items():
        allow_note = noted is not None and rule not in ANTI_CHEAT_RULES
        for m in pat.finditer(code):
            matched = m.group(0).strip()
            if rule == "raw-mem-addr" and matched.rstrip("uUlL").lower() in RAW_MEM_ADDR_ALLOW:
                continue
            ln = code.count("\n", 0, m.start()) + 1
            if allow_note and ln in noted:
                continue
            out.append((ln, rule, matched))
    return out


_VOID_SUPPRESSION_RE = re.compile(r"^\s*\(void\)\s*\w+\s*;\s*$", re.M)
_SUSPECT_VOID_RE = re.compile(
    r"^\s*\(void\)\s*(?:local_slot_|frame_|sp_|saved_val|acc_val|cur_val|next_val|state_val|cur_arg|f_tmp|f_acc|step_val)\w*\s*;\s*$",
    re.M,
)


def _dead_store_suppression_findings(code: str) -> list[tuple[int, str, str]]:
    out: list[tuple[int, str, str]] = []
    matches = list(FUNC_DEF_RE.finditer(code))
    for i, m in enumerate(matches):
        end = matches[i + 1].start() if i + 1 < len(matches) else len(code)
        body = code[m.start() : end]
        susp = len(_SUSPECT_VOID_RE.findall(body))
        tot = len(_VOID_SUPPRESSION_RE.findall(body))
        if susp >= 6 or tot >= 20:
            ln = code.count("\n", 0, m.start()) + 1
            out.append((ln, "dead-store-suppression", f"{max(susp, tot)}x (void) <var>; in {m.group(1)}"))
    return out


def load_verify_exceptions(repo: Path) -> list[dict[str, str]]:
    data = load_json_if(repo / "config" / "verify_exceptions.json")
    raw_list = data.get("exceptions", [])
    out: list[dict[str, str]] = []
    if isinstance(raw_list, list):
        for item in raw_list:
            if not isinstance(item, dict):
                continue
            rule = str(item.get("rule", "") or "").strip()
            if not rule:
                continue
            out.append({
                "rule": rule,
                "file": str(item.get("file", "") or "").strip().replace("\\", "/"),
                "symbol": str(item.get("symbol", "") or "").strip(),
                "reason": str(item.get("reason", "") or "").strip(),
            })
    return out


def is_exception_allowed(exceptions: list[dict[str, str]], rule: str, rel: str, detail: str) -> bool:
    rel_norm = rel.replace("\\", "/")
    for ex in exceptions:
        if ex["rule"] not in (rule, "*"):
            continue
        fpat = ex["file"]
        sym = ex["symbol"]
        if fpat and not (fnmatch.fnmatch(rel_norm, fpat) or rel_norm == fpat):
            continue
        if sym and sym not in detail:
            continue
        if fpat or sym:
            return True
    return False


def _geiger_shape_findings(code: str) -> list[tuple[int, str, str]]:
    out: list[tuple[int, str, str]] = []
    matches = list(FUNC_DEF_RE.finditer(code))
    for i, m in enumerate(matches):
        sig = m.group(0)
        end = matches[i + 1].start() if i + 1 < len(matches) else len(code)
        body = code[m.start() : end]
        ln = code.count("\n", 0, m.start()) + 1
        param_hits = sorted(set(GEIGER_PARAM_RE.findall(sig)))
        if param_hits:
            out.append((ln, "geiger-shape", f"{m.group(1)}: {', '.join(param_hits[:4])}"))
            continue
        ident_hits = sorted(set(GEIGER_IDENT_RE.findall(body)))
        if len(ident_hits) >= 2:
            out.append((ln, "geiger-shape", f"{m.group(1)}: {', '.join(ident_hits[:4])}"))
    return out


def scan_dirty_comments(path: Path, raw: str | None = None) -> list[tuple[int, str, str]]:
    if raw is None:
        raw = path.read_text(encoding="utf-8", errors="replace")
    out: list[tuple[int, str, str]] = []
    for m in COMMENTS_AND_STRINGS_RE.finditer(raw):
        tok = m.group(0)
        if not (tok.startswith("//") or tok.startswith("/*")):
            continue
        base_ln = raw.count("\n", 0, m.start()) + 1
        for kind, pat in DIRTY_COMMENT_PATTERNS:
            for km in pat.finditer(tok):
                ln = base_ln + tok.count("\n", 0, km.start())
                snippet = km.group(0).strip().replace("\n", " ")[:60]
                out.append((ln, "dirty-comment", f"{kind}: {snippet}"))
    return out


def scan_shared_type_duplicates(
    repo: Path,
    studio_h: list[Path],
    studio_c: list[Path],
) -> tuple[list[tuple[str, int, str, str]], dict[str, list[tuple[int, str, str]]]]:
    def _hdr_sort_key(p: Path) -> tuple[int, str]:
        rel = p.relative_to(repo).as_posix()
        if rel.startswith("include/types/"):
            return (0, rel)
        if rel.startswith("include/"):
            return (1, rel)
        return (2, rel)

    canonical_owner: dict[str, str] = {}
    hdr_findings: list[tuple[str, int, str, str]] = []
    for hp in sorted(studio_h, key=_hdr_sort_key):
        rel = hp.relative_to(repo).as_posix()
        raw = hp.read_text(encoding="utf-8", errors="replace")
        text = blank_comments_and_strings(raw)
        for m in TOP_LEVEL_STRUCT_RE.finditer(text):
            is_typedef, tag, body, typedef_name = m.group(1), m.group(2) or "", m.group(3), m.group(4) or ""
            if not (is_typedef and typedef_name) and not tag:
                continue
            name = typedef_name if (is_typedef and typedef_name) else tag
            if not name or not body.strip():
                continue
            if name not in canonical_owner:
                canonical_owner[name] = rel
            elif canonical_owner[name] != rel:
                ln = text.count("\n", 0, m.start()) + 1
                hdr_findings.append((rel, ln, "shared-type-dup", f"{name} (canonical: {canonical_owner[name]})"))

    c_findings_by_rel: dict[str, list[tuple[int, str, str]]] = {}
    for cp in studio_c:
        rel = cp.relative_to(repo).as_posix()
        raw = cp.read_text(encoding="utf-8", errors="replace")
        text = blank_comments_and_strings(raw)
        for m in TOP_LEVEL_STRUCT_RE.finditer(text):
            is_typedef, tag, body, typedef_name = m.group(1), m.group(2) or "", m.group(3), m.group(4) or ""
            if not (is_typedef and typedef_name) and not tag:
                continue
            name = typedef_name if (is_typedef and typedef_name) else tag
            if name and body.strip() and name in canonical_owner:
                ln = text.count("\n", 0, m.start()) + 1
                c_findings_by_rel.setdefault(rel, []).append(
                    (ln, "shared-type-dup", f"{name} (canonical: {canonical_owner[name]})")
                )
    return hdr_findings, c_findings_by_rel


def anti_cheat_findings(
    c_path: Path,
    text: str | None = None,
    code: str | None = None,
) -> list[tuple[int, str, str]]:
    if code is None:
        if text is None:
            text = c_path.read_text(encoding="utf-8", errors="replace")
        code = blank_comments_and_strings(text)
    out = _iter_rule_findings(code, ANTI_CHEAT_RULES)
    out.extend(_dead_store_suppression_findings(code))
    out.extend(_geiger_shape_findings(code))
    return out


def builtin_lint_findings(
    c_path: Path,
    allow_part_filenames: bool = False,
    text: str | None = None,
    code: str | None = None,
) -> list[tuple[int, str, str]]:
    if text is None:
        text = c_path.read_text(encoding="utf-8", errors="replace")
    if code is None:
        code = blank_comments_and_strings(text)
    noted: set[int] = set()
    for lineno, line in enumerate(text.splitlines(), 1):
        note = MATCH_NOTE_RE.search(line)
        if note:
            noted.add(lineno + 1 if not line[: note.start()].strip() else lineno)

    out: list[tuple[int, str, str]] = []
    if BATCH_FILENAME_RE.search(c_path.stem):
        out.append((1, "batch-filename", c_path.name))
    if not allow_part_filenames and PART_FILENAME_RE.search(c_path.stem):
        out.append((1, "part-filename", c_path.name))
    out.extend(_iter_rule_findings(code, BUILTIN_READABILITY_RULES, noted))
    out.extend(_dead_store_suppression_findings(code))
    out.extend(_geiger_shape_findings(code))
    return out


def load_local_linters(repo: Path):
    tools_dir = repo / "tools"
    lint_mod = None
    scan_mod = None
    if (tools_dir / "lint_readability.py").is_file():
        sys.path.insert(0, str(tools_dir))
        try:
            import lint_readability as lr  # type: ignore
            if getattr(lr, "ROOT", None) and Path(lr.ROOT).resolve() == repo.resolve():
                lint_mod = lr
        except Exception:
            lint_mod = None
        if (tools_dir / "readability_scan.py").is_file():
            try:
                import readability_scan as rs  # type: ignore
                if getattr(rs, "ROOT", None) and Path(rs.ROOT).resolve() == repo.resolve():
                    scan_mod = rs
            except Exception:
                scan_mod = None
    return lint_mod, scan_mod


def scan_structs(headers: list[Path]) -> list[dict[str, Any]]:
    rows: list[dict[str, Any]] = []
    for hdr in headers:
        raw = hdr.read_text(encoding="utf-8", errors="replace")
        raw_lines = raw.splitlines()
        text = blank_comments_and_strings(raw)
        for m in STRUCT_RE.finditer(text):
            tag, body, typedef_name = m.group(1), m.group(2), m.group(3)
            body_offset = m.start(2)
            name = typedef_name or tag
            if not name:
                continue
            fields = 0
            named = 0
            padding = 0
            todo_fields = 0
            for fm in FIELD_DECL_RE.finditer(body):
                start_ln = raw.count("\n", 0, body_offset + fm.start())
                end_ln = raw.count("\n", 0, body_offset + fm.end())
                decl_snippet = "\n".join(raw_lines[start_ln : end_ln + 1])
                line_has_todo = bool(TODO_COMMENT_RE.search(decl_snippet))
                for part in fm.group(2).split(","):
                    ident = part.strip().lstrip("*")
                    ident = re.split(r"[\[:=]", ident, maxsplit=1)[0].strip()
                    if not ident:
                        continue
                    if PADDING_FIELD_RE.match(ident):
                        padding += 1
                    else:
                        fields += 1
                        if not UNKNOWN_FIELD_RE.match(ident):
                            named += 1
                        if line_has_todo:
                            todo_fields += 1
            if fields > 0:
                rows.append({
                    "name": name,
                    "fields": fields,
                    "named_fields": named,
                    "padding_fields": padding,
                    "todo_fields": todo_fields,
                    "is_wave_dup": bool(WAVE_STRUCT_NAME_RE.search(name)),
                })
    return rows


def scan_wave_structs(repo: Path, headers: list[Path]) -> list[tuple[str, str]]:
    out: list[tuple[str, str]] = []
    for hdr in headers:
        rel = hdr.relative_to(repo).as_posix()
        raw = hdr.read_text(encoding="utf-8", errors="replace")
        text = blank_comments_and_strings(raw)
        for tag, _body, typedef_name in STRUCT_RE.findall(text):
            name = typedef_name or tag
            if name and WAVE_STRUCT_NAME_RE.search(name):
                out.append((rel, name))
    return out


def scan_source_debt(c_paths: list[Path], scan_mod: Any) -> dict[str, int]:
    local_volatile = 0
    for cp in c_paths:
        raw = cp.read_text(encoding="utf-8", errors="replace")
        code = blank_comments_and_strings(raw)
        local_volatile += len(LOCAL_VOLATILE_RE.findall(code))

    if scan_mod is not None and hasattr(scan_mod, "source_measures"):
        try:
            res = dict(scan_mod.source_measures(c_paths))
            res.setdefault("local_volatile", local_volatile)
            return res
        except Exception:
            pass

    totals = {
        "field_uses": 0,
        "named_field_uses": 0,
        "bit_ops": 0,
        "named_bit_ops": 0,
        "fn_ptr_casts": 0,
        "match_comments": 0,
        "gotos": 0,
        "long_comments": 0,
        "comment_unk_names": 0,
        "raw_case_labels": 0,
        "raw_state_values": 0,
        "plain_pointer_casts": 0,
        "placeholder_params": 0,
        "raw_float_constants": 0,
        "local_declarations": 0,
        "local_declarations_in_headers": 0,
        "local_volatile": local_volatile,
    }
    ptr_cast_re = re.compile(r"\(\s*(?:u8|s8|u16|s16|u32|s32|char|void)\s*\*+\s*\)")
    case_re = re.compile(r"\bcase\s+(?:-?\d+|0x[0-9A-Fa-f]+)\s*:")
    for cp in c_paths:
        raw = cp.read_text(encoding="utf-8", errors="replace")
        code = blank_comments_and_strings(raw)
        for f in re.findall(r"(?:->|(?<![\w.)\]]\d)\.)\s*([A-Za-z_]\w*)", code):
            totals["field_uses"] += 1
            if not UNKNOWN_FIELD_RE.match(f):
                totals["named_field_uses"] += 1
        totals["fn_ptr_casts"] += len(re.findall(r"\(\s*\w[\w\s*]*\(\s*\*\s*\)\s*\([^()]*\)\s*\)", code))
        totals["match_comments"] += len(re.findall(r"//\s*match:", raw))
        totals["gotos"] += len(re.findall(r"\bgoto\b", code))
        totals["raw_case_labels"] += len(case_re.findall(code))
        totals["plain_pointer_casts"] += len(ptr_cast_re.findall(code))
    return totals


def slugify_game_title(title: str) -> str:
    parts = re.findall(r"[a-z0-9]+", (title or "").lower())
    return "-".join(parts) or "game"


def find_export_dir(repo: Path, game_title: str) -> Path | None:
    if repo.parent.name.lower() == "exports" and repo.name.endswith("-decomp") and check_export_ready(repo):
        return repo
    exports_roots: list[Path] = []
    if repo.name.lower() in ("decomp", "decompiled") and repo.parent.parent.name.lower() == "semantic":
        exports_roots.append(repo.parents[2] / "exports")
    exports_roots.append(HUB_ROOT / "exports")

    slugs = []
    for cand_title in (repo.parent.name, game_title):
        s = slugify_game_title(cand_title)
        if s not in slugs:
            slugs.append(s)

    seen: set[Path] = set()
    for eroot in exports_roots:
        for s in slugs:
            cand = eroot / f"{s}-decomp"
            if cand in seen:
                continue
            seen.add(cand)
            if cand.is_dir():
                return cand
    # Return default expected path even if missing so diagnostics show target
    return exports_roots[0] / f"{slugs[0]}-decomp"


def check_export_ready(export_dir: Path | None) -> bool:
    if export_dir is None or not export_dir.is_dir():
        return False
    if not (export_dir / "README.md").is_file() or not (export_dir / ".gitignore").is_file():
        return False
    src_dir = export_dir / "src"
    if not src_dir.is_dir():
        return False
    has_c = False
    for root, dirs, files in os.walk(export_dir):
        dirs[:] = [d for d in dirs if d != ".git"]
        for fname in files:
            p = Path(root) / fname
            ext = p.suffix.lower()
            if ext in FORBIDDEN_EXPORT_EXTS:
                return False
            if ext == ".c" and src_dir in p.parents:
                has_c = True
    return has_c


def scan_polish_readiness(
    repo: Path,
    game_title: str,
    c_paths: list[Path],
    h_paths: list[Path],
    data_addr_to_name: dict[int, str],
    clean_c_pct: float,
    verified_pct: float,
) -> dict[str, Any]:
    hex_globals_set: set[str] = set()
    hex_func_refs = 0
    ptr_cast_helpers = 0
    oversized_files = 0
    max_file_lines = 0

    for name in data_addr_to_name.values():
        if HEX_GLOBAL_RE.search(name):
            hex_globals_set.add(name)

    for hp in h_paths:
        raw = hp.read_text(encoding="utf-8", errors="replace")
        for m in HEX_GLOBAL_RE.finditer(raw):
            hex_globals_set.add(m.group(0))

    for cp in c_paths:
        raw = cp.read_text(encoding="utf-8", errors="replace")
        lines = len(raw.splitlines())
        nbytes = cp.stat().st_size if cp.is_file() else len(raw.encode("utf-8", errors="replace"))
        if lines > max_file_lines:
            max_file_lines = lines
        if lines > POLISH_MAX_FILE_LINES or nbytes > POLISH_MAX_FILE_BYTES:
            oversized_files += 1
        for m in HEX_GLOBAL_RE.finditer(raw):
            hex_globals_set.add(m.group(0))
        hex_func_refs += len(HEX_FUNC_REF_RE.findall(raw))
        ptr_cast_helpers += len(PTR_CAST_HELPER_RE.findall(raw))

    export_dir = find_export_dir(repo, game_title)
    export_ready = check_export_ready(export_dir)
    modular_ok = len(c_paths) > 0 and oversized_files == 0

    gates = [
        len(hex_globals_set) == 0,
        hex_func_refs == 0,
        ptr_cast_helpers == 0,
        modular_ok,
        export_ready,
    ]
    gates_passed = sum(1 for g in gates if g)
    base_pct = min(100.0, max(0.0, min(clean_c_pct, verified_pct))) if len(c_paths) > 0 else 0.0
    polish_pct = round((base_pct / 100.0) * (gates_passed / 5.0) * 100.0, 2)
    ready = base_pct >= 99.9 and gates_passed == 5

    return {
        "percent": polish_pct,
        "ready": ready,
        "gates_passed": gates_passed,
        "gates_total": 5,
        "hex_globals": len(hex_globals_set),
        "hex_func_refs": hex_func_refs,
        "ptr_cast_helpers": ptr_cast_helpers,
        "oversized_files": oversized_files,
        "max_file_lines": max_file_lines,
        "c_file_count": len(c_paths),
        "export_ready": export_ready,
        "export_dir": f"exports/{export_dir.name}" if export_dir else "",
        "hex_globals_sample": sorted(hex_globals_set)[:10],
    }


def _build_include_flags(repo: Path) -> list[str]:
    incs: list[str] = []
    for base in (repo / "include", repo / "src", repo / "src" / "game"):
        if base.is_dir():
            incs.append(f"-I{base}")
    src_dir = repo / "src"
    if src_dir.is_dir():
        for sd in sorted(src_dir.iterdir()):
            if sd.is_dir() and sd.name.lower() in SDK_SUBDIR_NAMES:
                incs.append(f"-I{sd}")
                for sub in sorted(sd.iterdir()):
                    if sub.is_dir():
                        incs.append(f"-I{sub}")
    return incs


def run_clang_syntax_checks(repo: Path, clang_exe: str | None, c_paths: list[Path], strict: bool) -> dict[str, bool]:
    if not c_paths:
        return {}
    if not clang_exe:
        return {c.relative_to(repo).as_posix(): False for c in c_paths}

    incs = _build_include_flags(repo)
    warn_flags = ["-Wall", "-Wextra", "-Werror"] if strict else ["-Wno-everything"]

    def check_one(c_path: Path) -> tuple[str, bool]:
        rel = c_path.relative_to(repo).as_posix()
        cmd = [clang_exe, "-std=gnu99", "-fsyntax-only", *warn_flags, *incs, str(c_path)]
        rc = subprocess.call(cmd, cwd=repo, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        return rel, (rc == 0)

    with ThreadPoolExecutor(max_workers=min(12, os.cpu_count() or 4)) as ex:
        return dict(ex.map(check_one, c_paths))


def run_format_check(repo: Path, studio_c: list[Path]) -> dict[str, list[tuple[int, str, str]]]:
    cf_exe = shutil.which("clang-format")
    if not cf_exe or not studio_c:
        return {}
    cfg_file = repo / ".clang-format"
    if not cfg_file.is_file():
        kiln_cfg = Path(__file__).resolve().parents[2] / ".clang-format"
        root_cfg = Path(__file__).resolve().parents[3] / ".clang-format"
        if kiln_cfg.is_file():
            cfg_file = kiln_cfg
        elif root_cfg.is_file():
            cfg_file = root_cfg
        else:
            return {}
    out: dict[str, list[tuple[int, str, str]]] = {}

    def _check(cp: Path) -> tuple[str, bool]:
        rel = cp.relative_to(repo).as_posix()
        rc = subprocess.call(
            [cf_exe, f"--style=file:{cfg_file}", "--dry-run", "--Werror", str(cp)],
            cwd=repo,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        return rel, (rc == 0)

    with ThreadPoolExecutor(max_workers=min(8, os.cpu_count() or 4)) as ex:
        for rel, ok in ex.map(_check, studio_c):
            if not ok:
                out[rel] = [(1, "format-drift", rel)]
    return out


def run_doctor(repo: Path, platform: str) -> int:
    clang_exe = find_clang()
    nm_exe = find_llvm_nm(clang_exe)
    cf_exe = shutil.which("clang-format")
    sym_path = repo / "config" / "symbol_addrs.txt"
    mode_path = repo / "config" / "decomp_mode.json"
    ex_path = repo / "config" / "verify_exceptions.json"
    recomp_dir = repo.parent / "recomp"
    inspect_files = [
        p for p in ("docs/rom_inspect.json", "docs/ps1_inspect.json", "docs/elf_summary.json", "docs/rpx_inspect.json")
        if (repo / p).is_file()
    ]
    nul_corrupt = scan_nul_corruption(repo)
    studio_c, sdk_c, studio_h = collect_source_files(repo)

    checks = [
        (clang_exe is not None, "clang", clang_exe or "missing (install LLVM/clang)"),
        (nm_exe is not None, "llvm-nm", nm_exe or "missing (symbol & ODR checks disabled)"),
        (cf_exe is not None, "clang-format (optional)", cf_exe or "not installed"),
        (sym_path.is_file(), "config/symbol_addrs.txt", "ok" if sym_path.is_file() else "missing"),
        (mode_path.is_file(), "config/decomp_mode.json (optional)", "ok" if mode_path.is_file() else "absent"),
        (ex_path.is_file(), "config/verify_exceptions.json (optional)", "ok" if ex_path.is_file() else "absent"),
        (bool(inspect_files), "baseline inspect JSON", ", ".join(inspect_files) if inspect_files else "missing"),
        (platform == "pc" or recomp_dir.is_dir(), "recomp/ truth oracle", str(recomp_dir) if recomp_dir.is_dir() else ("n/a (PC)" if platform == "pc" else "missing")),
        (len(nul_corrupt) == 0, "NUL-byte integrity", "ok" if not nul_corrupt else f"{len(nul_corrupt)} corrupt: {', '.join(nul_corrupt[:5])}"),
    ]

    print(f"[semantic_verify --doctor] {platform.upper()} repo={repo} | standards={STANDARDS_VERSION}")
    print(f"  sources: {len(studio_c)} studio .c, {len(sdk_c)} sdk .c, {len(studio_h)} studio .h")
    missing_required = 0
    for ok, label, detail in checks:
        mark = "OK" if ok else ("INFO" if "optional" in label else "MISSING")
        if mark == "MISSING":
            missing_required += 1
        print(f"  [{mark:7}] {label}: {detail}")
    return 1 if missing_required > 0 else 0


def run_clang_and_symbol_checks(
    repo: Path,
    clang_exe: str,
    nm_exe: str,
    studio_c: list[Path],
    sdk_c: list[Path],
    strict: bool,
    known_syms: set[str],
) -> tuple[dict[str, bool], dict[str, list[str]], dict[str, list[str]]]:
    if not studio_c:
        return {}, {}, {}

    incs = _build_include_flags(repo)
    warn_flags = ["-Wall", "-Wextra", "-Werror"] if strict else ["-Wno-everything"]
    clang_ok_map: dict[str, bool] = {}
    unresolved_by_rel: dict[str, list[str]] = {}
    duplicate_defs_by_rel: dict[str, list[str]] = {}

    with tempfile.TemporaryDirectory() as td:
        td_path = Path(td)
        jobs: list[tuple[bool, str, Path, str]] = []
        for idx, cp in enumerate(studio_c):
            jobs.append((True, cp.relative_to(repo).as_posix(), cp, f"u_{idx}.o"))
        for idx, cp in enumerate(sdk_c):
            jobs.append((False, cp.relative_to(repo).as_posix(), cp, f"sdk_{idx}.o"))

        def compile_one(item: tuple[bool, str, Path, str]) -> tuple[bool, str, str, bool]:
            is_studio, rel, cp, obj_name = item
            flags = warn_flags if is_studio else ["-Wno-everything"]
            cmd = [clang_exe, "-std=gnu99", "-c", "-O0", *flags, *incs, str(cp), "-o", str(td_path / obj_name)]
            rc = subprocess.call(cmd, cwd=repo, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            return is_studio, rel, obj_name, (rc == 0)

        with ThreadPoolExecutor(max_workers=min(12, os.cpu_count() or 4)) as ex:
            compiled = list(ex.map(compile_one, jobs))

        all_ok_objs: list[str] = []
        studio_ok_objs: list[tuple[str, str]] = []
        for is_studio, rel, obj_name, ok in compiled:
            if is_studio:
                clang_ok_map[rel] = ok
            if ok:
                all_ok_objs.append(obj_name)
                if is_studio:
                    studio_ok_objs.append((rel, obj_name))

        obj_to_rel = {obj_name: rel for rel, obj_name in studio_ok_objs}
        defined_across_repo: set[str] = set()
        strong_def_owners: dict[str, list[str]] = {}
        for i in range(0, len(all_ok_objs), 200):
            chunk = all_ok_objs[i : i + 200]
            try:
                out_d = subprocess.check_output(
                    [nm_exe, "--defined-only", "--format=posix", *chunk],
                    cwd=td_path,
                    text=True,
                    errors="replace",
                    stderr=subprocess.DEVNULL,
                )
            except subprocess.CalledProcessError:
                continue
            cur_obj: str | None = chunk[0] if len(chunk) == 1 else None
            for line in out_d.splitlines():
                s = line.strip()
                if not s:
                    continue
                if s.endswith(":"):
                    cur_obj = s[:-1]
                    continue
                parts = s.split()
                if len(parts) >= 2 and parts[1] in ("T", "D", "B", "R", "C", "W"):
                    sym = parts[0]
                    defined_across_repo.add(sym)
                    if (
                        parts[1] in ("T", "D", "B", "R")
                        and cur_obj in obj_to_rel
                        and not sym.startswith("_")
                    ):
                        owner_rel = obj_to_rel[cur_obj]
                        owners = strong_def_owners.setdefault(sym, [])
                        if owner_rel not in owners:
                            owners.append(owner_rel)

        for sym, owners in sorted(strong_def_owners.items()):
            if len(owners) > 1:
                for owner_rel in owners:
                    others = [o for o in owners if o != owner_rel]
                    duplicate_defs_by_rel.setdefault(owner_rel, []).append(
                        f"{sym} (also in {', '.join(others[:2])})"
                    )

        per_file_undef: dict[str, set[str]] = {}
        for i in range(0, len(studio_ok_objs), 200):
            chunk = studio_ok_objs[i : i + 200]
            try:
                out_u = subprocess.check_output(
                    [nm_exe, "--undefined-only", "--format=posix", *[obj_name for _, obj_name in chunk]],
                    cwd=td_path,
                    text=True,
                    errors="replace",
                    stderr=subprocess.DEVNULL,
                )
            except subprocess.CalledProcessError:
                continue
            cur_rel: str | None = chunk[0][0] if len(chunk) == 1 else None
            for line in out_u.splitlines():
                s = line.strip()
                if not s:
                    continue
                if s.endswith(":"):
                    cur_rel = obj_to_rel.get(s[:-1])
                    continue
                parts = s.split()
                if cur_rel is not None and len(parts) >= 2 and parts[1] == "U":
                    per_file_undef.setdefault(cur_rel, set()).add(parts[0])

        for rel, _ in studio_ok_objs:
            undefs = per_file_undef.get(rel, set())
            missing = sorted(
                sym for sym in undefs
                if sym not in defined_across_repo and sym not in known_syms and not is_allowed_runtime_sym(sym)
            )
            if missing:
                unresolved_by_rel[rel] = missing

    return clang_ok_map, unresolved_by_rel, duplicate_defs_by_rel


def extract_defined_funcs_with_linkage(
    c_path: Path,
    raw: str | None = None,
    code: str | None = None,
) -> list[tuple[str, bool]]:
    if code is None:
        if raw is None:
            raw = c_path.read_text(encoding="utf-8", errors="replace")
        code = blank_comments_and_strings(raw)
    defs: list[tuple[str, bool]] = []
    for dm in FUNC_DEF_RE.finditer(code):
        fn = dm.group(1)
        if fn not in ("if", "while", "for", "switch", "else", "return", "sizeof"):
            is_static = bool(re.search(r"\bstatic\b", dm.group(0)))
            defs.append((fn, is_static))
    return defs


def extract_defined_funcs(c_path: Path) -> list[str]:
    return [fn for fn, _ in extract_defined_funcs_with_linkage(c_path)]


def scan_nul_corruption(repo: Path) -> list[str]:
    """Return sorted repo-relative paths of source/header/config files containing NUL bytes."""
    corrupt: list[str] = []
    scan_roots = (
        (repo / "src", (".c",)),
        (repo / "include", (".h",)),
        (repo / "config", (".json", ".txt")),
    )
    for root, exts in scan_roots:
        if not root.is_dir():
            continue
        for p in sorted(root.rglob("*")):
            if p.is_file() and p.suffix.lower() in exts:
                try:
                    if b"\x00" in p.read_bytes():
                        corrupt.append(p.relative_to(repo).as_posix())
                except OSError:
                    pass
    return corrupt


def read_oracle_stats(repo: Path) -> tuple[int, int, int, int, int]:
    """Return (override_func_count, shadow_fn_count, trace_only_count, shadow_calls, shadow_mismatches)."""
    override_count = 0
    shadow_fn_count = 0
    trace_only_count = 0
    for rel in ("config/semantic_overrides.json", "config/overrides.json", "overrides.json"):
        data = load_json_if(repo / rel)
        if isinstance(data.get("functions"), list):
            funcs_list = data["functions"]
            override_count = len(funcs_list)
            for fn in funcs_list:
                vmode = str(fn.get("verify_mode", "shadow_pure") if isinstance(fn, dict) else "shadow_pure")
                if vmode in ("shadow_pure", "shadow_struct"):
                    shadow_fn_count += 1
                elif vmode == "trace_only":
                    trace_only_count += 1
            break

    rep = load_json_if(repo / "build" / "semantic_verify_report.json")
    calls = int(rep.get("shadow_calls", 0) or 0)
    mismatches = int(rep.get("shadow_mismatches", 0) or 0)
    return override_count, shadow_fn_count, trace_only_count, calls, mismatches


def synthesize_baseline(repo: Path, platform: str, sym_info: dict[str, Any]) -> dict[str, Any]:
    """Build baseline game/id/totals from elf_summary.json, rom_inspect.json, or ps1_inspect.json."""
    elf_sum = load_json_if(repo / "docs" / "elf_summary.json")
    rom_sum = load_json_if(repo / "docs" / "rom_inspect.json")
    ps1_sum = load_json_if(repo / "docs" / "ps1_inspect.json")
    rpx_sum = load_json_if(repo / "docs" / "rpx_inspect.json")
    cfg = load_json_if(repo / "config" / "decomp_mode.json")

    game_title = str(cfg.get("game") or "")
    binary_id = str(cfg.get("binary_id") or "")
    total_code = 0
    total_funcs = 0
    total_data = 0

    if platform == "n64" and rom_sum:
        game_title = game_title or str(rom_sum.get("title") or repo.parent.name)
        binary_id = binary_id or str(rom_sum.get("game_id") or "N64 ROM")
        total_code = int(rom_sum.get("text_kb", 0)) * 1024
        total_funcs = int(rom_sum.get("jr_ra_count") or rom_sum.get("prologs_nonleaf") or 0)
        total_data = max(0, int(rom_sum.get("rom_bytes", 0)) - total_code)
    elif platform == "ps1" and ps1_sum:
        be = ps1_sum.get("boot_exe", {}) if isinstance(ps1_sum.get("boot_exe"), dict) else {}
        game_title = game_title or repo.parent.name
        binary_id = binary_id or str(be.get("exe_name") or "PS-X EXE")
        total_code = int(be.get("t_size", 0))
        total_funcs = max(len(sym_info["func_addr_to_name"]), max(1, total_code // 220) if total_code else 0)
        total_data = int(be.get("d_size", 0)) + int(be.get("b_size", 0))
    elif platform == "wiiu" and rpx_sum:
        game_title = game_title or str(rpx_sum.get("game") or repo.parent.name)
        binary_id = binary_id or str(rpx_sum.get("binary_id") or rpx_sum.get("rpx_name") or "WIIU RPX")
        total_code = int(rpx_sum.get("total_code", 0) or 0)
        total_funcs = max(int(rpx_sum.get("total_functions", 0) or 0), len(sym_info["func_addr_to_name"]))
        total_data = int(rpx_sum.get("total_data", 0) or 0)
    elif elf_sum:
        game_title = game_title or repo.parent.name
        binary_id = binary_id or str(elf_sum.get("elf_name") or "PS2 ELF")
        total_funcs = max(int(elf_sum.get("estimated_mips_stack_prologues", 0)), len(sym_info["func_addr_to_name"]))
        secs = elf_sum.get("sections", [])
        text_bytes = 0
        sec_data_bytes = 0
        if isinstance(secs, list) and secs:
            for s in secs:
                if not isinstance(s, dict):
                    continue
                sname = str(s.get("name", ""))
                ssz = int(s.get("size", 0) or 0)
                if sname in (".text", ".vutext"):
                    text_bytes += ssz
                elif sname in (".data", ".rodata", ".sdata", ".lit4", ".vudata", ".sbss", ".bss", ".vubss"):
                    sec_data_bytes += ssz
        if text_bytes > 0:
            total_code = text_bytes
            total_data = sec_data_bytes
        else:
            segs = elf_sum.get("segments", [])
            if isinstance(segs, list) and segs:
                rwx_bytes = sum(
                    int(s.get("file_size", 0) or 0)
                    for s in segs
                    if isinstance(s, dict) and "X" in str(s.get("flags", "")).upper()
                )
                non_exec_data = sum(
                    int(s.get("mem_size", 0) or 0)
                    for s in segs
                    if isinstance(s, dict) and "X" not in str(s.get("flags", "")).upper()
                )
                if rwx_bytes > 0:
                    total_code = rwx_bytes
                    total_data = non_exec_data
                else:
                    nonzero_segs = [
                        s for s in segs
                        if isinstance(s, dict) and int(s.get("file_size", 0) or 0) > 0
                    ]
                    if nonzero_segs:
                        largest = max(nonzero_segs, key=lambda s: int(s.get("file_size", 0) or 0))
                        total_code = int(largest.get("file_size", 0) or 0)
                        total_data = sum(
                            int(s.get("mem_size", 0) or 0)
                            for s in segs
                            if isinstance(s, dict) and s is not largest
                        )
                    else:
                        total_code = int(elf_sum.get("size_bytes", 0) or 0)
            else:
                total_code = int(elf_sum.get("size_bytes", 0) or 0)
    else:
        game_title = game_title or (repo.parent.name if repo.name.lower() in ("decomp",) or repo.name.endswith("-decomp") else repo.name)
        binary_id = binary_id or platform.upper()

    total_funcs = max(total_funcs, len(sym_info["func_addr_to_name"]))
    return {
        "game": game_title or repo.name,
        "binary_id": binary_id,
        "total_code": max(total_code, 0),
        "total_functions": max(total_funcs, 0),
        "total_data": max(total_data, 0),
    }


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--repo", type=Path, default=Path("."), help="Target decomp repository directory")
    ap.add_argument("--platform", choices=["n64", "ps1", "ps2", "pc", "wiiu"], default=None)
    ap.add_argument("--strict", action="store_true", help="Enable -Wall -Wextra -Werror in host Clang check")
    ap.add_argument("--require-polish", action="store_true", help="Fail if Stage 5 Decomp Ready polish/export gates are not 100%%")
    ap.add_argument("--init-catalog", action="store_true", help="Synthesize baseline counts if functions_catalog.json is absent")
    ap.add_argument("--observer", action="store_true", help="Notify Decomp Observer after emitting summary.json")
    ap.add_argument("--clang-results", type=Path, default=None, help="Optional precomputed JSON map of relpath -> bool")
    ap.add_argument("--allow-part-filenames", action="store_true", help="Allow legacy numbered _partXX/_chunkXX filenames")
    ap.add_argument("--allow-wave-structs", action="store_true", help="Allow legacy per-wave/per-part duplicated structs")
    ap.add_argument("--allow-shared-type-dups", action="store_true", help="Allow legacy duplicate struct definitions across headers")
    ap.add_argument("--require-shadow", action="store_true", help="Fail if oracle_overrides > 0 without clean shadow verification runs")
    ap.add_argument("--doctor", action="store_true", help="Run preflight tool/repo health check and exit")
    ap.add_argument("--dry-run", action="store_true", help="Analyze and report without writing summary.json, badges, or readability.json")
    ap.add_argument("--skip-clang", action="store_true", help="Skip clang/llvm-nm for fast lint-only preview (forces --dry-run)")
    ap.add_argument("--max-diagnostics", type=int, default=25, help="Max detailed file:line REFUSE diagnostic lines to print")
    ap.add_argument("--check-format", action="store_true", help="Check studio .c files with clang-format --dry-run --Werror if configured")
    ap.add_argument("--json-summary", action="store_true", help="Emit compact JSON_SUMMARY line for batch audit tooling")
    args = ap.parse_args()

    repo = args.repo.resolve()
    if not repo.is_dir():
        print(f"[semantic_verify] Repo directory not found: {repo}", file=sys.stderr)
        return 2

    verify_cfg = load_json_if(repo / "config" / "verify_config.json")
    allow_part_filenames = bool(args.allow_part_filenames or verify_cfg.get("allow_part_filenames", False))
    allow_wave_structs = bool(args.allow_wave_structs or verify_cfg.get("allow_wave_structs", False))
    allow_shared_type_dups = bool(args.allow_shared_type_dups or verify_cfg.get("allow_shared_type_dups", False))

    platform = detect_platform(repo, args.platform)
    if args.doctor:
        return run_doctor(repo, platform)

    mode, verify_label = detect_mode_and_verify(repo, platform)
    if args.skip_clang and not args.dry_run:
        print("[semantic_verify] note: --skip-clang implies --dry-run (skipping writes to summary.json)")
        args.dry_run = True
    exceptions = load_verify_exceptions(repo)
    exceptions_applied = 0

    # Delegate directly if repo has custom tools/update_progress_win.py AND functions_catalog.json (e.g., er-decomp)
    er_updater = repo / "tools" / "update_progress_win.py"
    catalog_path = repo / "config" / "functions_catalog.json"
    if er_updater.is_file() and catalog_path.is_file() and not args.strict:
        build_win = repo / "tools" / "build_win.py"
        if build_win.is_file():
            rc = subprocess.call([sys.executable, str(build_win)], cwd=repo)
        else:
            rc = subprocess.call([sys.executable, str(er_updater)], cwd=repo)
        if rc == 0 and args.observer and OBSERVER_SCRIPT.is_file():
            sum_data = load_json_if(repo / "docs" / "progress" / "summary.json")
            gname = str(sum_data.get("game") or repo.parent.name)
            subprocess.call([
                sys.executable, str(OBSERVER_SCRIPT),
                "--platform", platform, "--game", gname, "--status", f"{verify_label} verified",
            ])
        return rc

    sym_info = parse_symbol_addrs(repo / "config" / "symbol_addrs.txt")
    known_syms = set(sym_info["all_names"])
    studio_c, sdk_c, studio_h = collect_source_files(repo)
    lint_mod, scan_mod = load_local_linters(repo)

    unresolved_by_rel: dict[str, list[str]] = {}
    duplicate_defs_by_rel: dict[str, list[str]] = {}
    if args.skip_clang:
        clang_ok_map = {cp.relative_to(repo).as_posix(): True for cp in studio_c}
        fallback_owners: dict[str, list[str]] = {}
        for cp in studio_c:
            rel_fb = cp.relative_to(repo).as_posix()
            for fn_fb, is_static_fb in extract_defined_funcs_with_linkage(cp):
                if not is_static_fb and not fn_fb.startswith("_"):
                    owners_fb = fallback_owners.setdefault(fn_fb, [])
                    if rel_fb not in owners_fb:
                        owners_fb.append(rel_fb)
        for fn_fb, owners_fb in sorted(fallback_owners.items()):
            if len(owners_fb) > 1:
                for owner_rel in owners_fb:
                    others_fb = [o for o in owners_fb if o != owner_rel]
                    duplicate_defs_by_rel.setdefault(owner_rel, []).append(
                        f"{fn_fb} (also in {', '.join(others_fb[:2])})"
                    )
    elif args.clang_results and args.clang_results.is_file():
        clang_ok_map = load_json_if(args.clang_results)
    else:
        clang_exe = find_clang()
        nm_exe = find_llvm_nm(clang_exe)
        if clang_exe and nm_exe and known_syms:
            clang_ok_map, unresolved_by_rel, duplicate_defs_by_rel = run_clang_and_symbol_checks(
                repo, clang_exe, nm_exe, studio_c, sdk_c, args.strict, known_syms
            )
        else:
            clang_ok_map = run_clang_syntax_checks(repo, clang_exe, studio_c, args.strict)
            fallback_owners: dict[str, list[str]] = {}
            for cp in studio_c:
                rel_fb = cp.relative_to(repo).as_posix()
                for fn_fb, is_static_fb in extract_defined_funcs_with_linkage(cp):
                    if not is_static_fb and not fn_fb.startswith("_"):
                        owners_fb = fallback_owners.setdefault(fn_fb, [])
                        if rel_fb not in owners_fb:
                            owners_fb.append(rel_fb)
            for fn_fb, owners_fb in sorted(fallback_owners.items()):
                if len(owners_fb) > 1:
                    for owner_rel in owners_fb:
                        others_fb = [o for o in owners_fb if o != owner_rel]
                        duplicate_defs_by_rel.setdefault(owner_rel, []).append(
                            f"{fn_fb} (also in {', '.join(others_fb[:2])})"
                        )

    shared_hdr_dups: list[tuple[str, int, str, str]] = []
    shared_c_dups: dict[str, list[tuple[int, str, str]]] = {}
    if not allow_shared_type_dups:
        shared_hdr_dups, shared_c_dups = scan_shared_type_duplicates(repo, studio_h, studio_c)

    format_findings_by_rel = run_format_check(repo, studio_c) if args.check_format else {}

    baseline = synthesize_baseline(repo, platform, sym_info)
    game_title = baseline["game"]
    binary_id = baseline["binary_id"]

    # Map known function names & addresses -> size if catalog exists
    elf_sum = load_json_if(repo / "docs" / "elf_summary.json")
    text_start = 0
    text_end = 0
    for sec in elf_sum.get("sections", []) if isinstance(elf_sum.get("sections"), list) else []:
        if isinstance(sec, dict) and sec.get("name") == ".text":
            sz = int(sec.get("size", 0) or 0)
            if sz > 0 and sec.get("vaddr") is not None:
                text_start = int(str(sec["vaddr"]), 0)
                text_end = text_start + sz
            break

    catalog = load_json_if(catalog_path)
    cat_funcs: dict[str, dict[str, Any]] = {}
    cat_by_addr: dict[int, dict[str, Any]] = {}
    cat_entries: list[tuple[str, int | None, int]] = []
    if isinstance(catalog.get("functions"), list):
        for entry in catalog["functions"]:
            if not isinstance(entry, dict) or not entry.get("name"):
                continue
            addr_raw = entry.get("addr") if entry.get("addr") is not None else entry.get("vram")
            addr_val: int | None = None
            if addr_raw is not None:
                try:
                    addr_val = int(str(addr_raw), 0)
                except ValueError:
                    addr_val = None
            if addr_val is not None and text_end > text_start and not (text_start <= addr_val < text_end):
                continue
            cname = str(entry["name"])
            csize = int(entry.get("size", 0) or 0)
            cat_funcs[cname] = entry
            if addr_val is not None:
                cat_by_addr[addr_val] = entry
            cat_entries.append((cname, addr_val, csize))

    func_map = sym_info["func_addr_to_name"]
    name_to_addr = {n: a for a, n in func_map.items()}

    authored_units: list[dict[str, Any]] = []
    verified_func_names: set[str] = set()
    clean_files = 0
    partial_files = 0
    unresolved_extern_files = 0
    unresolved_extern_counts: dict[str, int] = {}
    total_lint = 0
    lint_by_rule: dict[str, int] = {}
    all_diagnostics: list[tuple[str, int, str, str]] = []
    total_lines = 0
    total_authored_funcs = 0
    total_authored_bytes = 0

    for cp in studio_c:
        rel = cp.relative_to(repo).as_posix()
        short_unit = rel[len("src/"):] if rel.startswith("src/") else rel
        if short_unit.endswith(".c"):
            short_unit = short_unit[:-2]

        raw = cp.read_text(encoding="utf-8", errors="replace")
        code = blank_comments_and_strings(raw)
        total_lines += raw.count("\n")

        raw_defs = extract_defined_funcs_with_linkage(cp, raw=raw, code=code)
        defs = [
            fn for fn, is_static in raw_defs
            if not is_static or fn in cat_funcs or fn in name_to_addr
        ]
        total_authored_funcs += len(defs)

        if lint_mod is not None and hasattr(lint_mod, "findings"):
            file_findings = list(lint_mod.findings(str(cp)))
            seen_findings = {(int(f[0]), str(f[1])) for f in file_findings if len(f) >= 2}
            if not allow_part_filenames and PART_FILENAME_RE.search(cp.stem) and (1, "part-filename") not in seen_findings:
                file_findings.append((1, "part-filename", cp.name))
                seen_findings.add((1, "part-filename"))
            for af in anti_cheat_findings(cp, text=raw, code=code):
                if (af[0], af[1]) not in seen_findings:
                    file_findings.append(af)
                    seen_findings.add((af[0], af[1]))
        else:
            file_findings = builtin_lint_findings(cp, allow_part_filenames=allow_part_filenames, text=raw, code=code)

        file_findings.extend(scan_dirty_comments(cp, raw=raw))
        file_findings.extend(shared_c_dups.get(rel, []))
        file_findings.extend(format_findings_by_rel.get(rel, []))

        dup_defs = duplicate_defs_by_rel.get(rel, [])
        for dinfo in dup_defs:
            file_findings.append((1, "duplicate-def", dinfo))

        missing_externs = unresolved_by_rel.get(rel, [])
        filtered_missing_externs: list[str] = []
        for sym in missing_externs:
            if is_exception_allowed(exceptions, "unresolved-extern", rel, sym):
                exceptions_applied += 1
            else:
                filtered_missing_externs.append(sym)
                file_findings.append((1, "unresolved-extern", sym))
                unresolved_extern_counts[sym] = unresolved_extern_counts.get(sym, 0) + 1
        if filtered_missing_externs:
            unresolved_extern_files += 1

        filtered_findings: list[tuple[int, str, str]] = []
        for item in file_findings:
            ln_item = int(item[0]) if len(item) >= 1 else 1
            rule_item = str(item[1]) if len(item) >= 2 else "lint"
            detail_item = str(item[2]) if len(item) >= 3 else ""
            if rule_item != "unresolved-extern" and is_exception_allowed(exceptions, rule_item, rel, detail_item):
                exceptions_applied += 1
                continue
            filtered_findings.append((ln_item, rule_item, detail_item))
        file_findings = filtered_findings

        total_lint += len(file_findings)
        for ln_item, rule_item, detail_item in file_findings:
            lint_by_rule[rule_item] = lint_by_rule.get(rule_item, 0) + 1
            all_diagnostics.append((rel, ln_item, rule_item, detail_item))
        if not file_findings:
            clean_files += 1

        clang_ok = bool(clang_ok_map.get(rel, False))
        is_verified = clang_ok and len(file_findings) == 0
        only_unk = (
            clang_ok
            and len(file_findings) > 0
            and all((len(item) >= 2 and str(item[1]) == "unresolved-unk") for item in file_findings)
        )
        if only_unk:
            partial_files += 1

        code_total = 0
        named_cnt = 0
        for fn in defs:
            entry = cat_funcs.get(fn)
            if entry is None and fn in name_to_addr:
                entry = cat_by_addr.get(name_to_addr[fn])
            if entry is not None:
                code_total += int(entry.get("size", 0))
            else:
                code_total += 128  # fallback estimate per authored C function when catalog absent
            if not AUTO_FUNC_RE.match(fn):
                named_cnt += 1
            if is_verified:
                verified_func_names.add(fn)

        total_authored_bytes += code_total
        authored_units.append({
            "category": "game",
            "name": short_unit,
            "code_total": code_total,
            "code_matched": code_total if is_verified else 0,
            "code_named": code_total if named_cnt == len(defs) else 0,
            "data_total": 0,
            "data_matched": 0,
            "functions_total": len(defs),
            "functions_matched": len(defs) if is_verified else 0,
            "functions_named": named_cnt,
            "authored_functions": len(defs),
            "complete": is_verified,
            "fuzzy": 100.0 if is_verified else 0.0,
            "status": (
                "Semantic C99" if is_verified
                else ("Partial" if only_unk else ("Lint issue" if clang_ok else "Compile err"))
            ),
        })

    # Totals & 3-tier quarantine accounting (Studio Game vs. Engine/Middleware vs. Console SDK)
    total_data = baseline["total_data"]
    engine_addrs = sym_info.get("engine_addrs", set())
    engine_names = sym_info.get("engine_names", set())
    func_sizes = sym_info.get("func_sizes", {})
    studio_sym_names = sym_info["func_names"] - sym_info["sdk_names"] - engine_names
    sdk_unit_funcs = max(len(sym_info["sdk_addrs"]), len(sym_info["sdk_names"]))
    engine_unit_funcs = max(len(engine_addrs), len(engine_names))
    quarantined_total_funcs = sdk_unit_funcs + engine_unit_funcs
    game_verified_bytes = sum(u["code_matched"] for u in authored_units)
    game_verified_funcs = sum(u["functions_matched"] for u in authored_units)

    if cat_entries:
        total_funcs = max(len(cat_entries), len(sym_info["func_names"]))
        sdk_unit_bytes = 0
        engine_unit_bytes = 0
        catalog_game_bytes = 0
        for cname, caddr, csize in cat_entries:
            is_cat_eng = (cname in engine_names) or (
                caddr is not None and caddr in engine_addrs and cname not in studio_sym_names
            )
            is_cat_sdk = (not is_cat_eng) and (
                (cname in sym_info["sdk_names"]) or (
                    caddr is not None and caddr in sym_info["sdk_addrs"] and cname not in studio_sym_names
                )
            )
            if is_cat_eng:
                engine_unit_bytes += csize
            elif is_cat_sdk:
                sdk_unit_bytes += csize
            else:
                catalog_game_bytes += csize
        quarantined_bytes = sdk_unit_bytes + engine_unit_bytes
        baseline_game_code = (
            max(0, baseline["total_code"] - quarantined_bytes)
            if baseline["total_code"] > quarantined_bytes
            else baseline["total_code"]
        )
        game_total_funcs = max(0, total_funcs - quarantined_total_funcs) if total_funcs > quarantined_total_funcs else total_funcs
        game_total_code = (
            max(catalog_game_bytes, total_authored_bytes)
            if catalog_game_bytes > 0
            else max(baseline_game_code, total_authored_bytes)
        )
    else:
        total_funcs = baseline["total_functions"]
        if cat_by_addr:
            sdk_unit_bytes = sum(int(e.get("size", 0)) for a, e in cat_by_addr.items() if a in sym_info["sdk_addrs"])
            engine_unit_bytes = sum(int(e.get("size", 0)) for a, e in cat_by_addr.items() if a in engine_addrs)
            catalog_game_bytes = sum(int(e.get("size", 0)) for a, e in cat_by_addr.items() if a not in sym_info["sdk_addrs"] and a not in engine_addrs)
        else:
            sdk_unit_bytes = sum(func_sizes.get(a, 0) for a in sym_info["sdk_addrs"])
            engine_unit_bytes = sum(func_sizes.get(a, 0) for a in engine_addrs)
            catalog_game_bytes = sum(
                func_sizes.get(a, 0) for a in sym_info["func_addr_to_name"]
                if a not in sym_info["sdk_addrs"] and a not in engine_addrs
            )
        quarantined_bytes = sdk_unit_bytes + engine_unit_bytes
        baseline_game_code = (
            max(0, baseline["total_code"] - quarantined_bytes)
            if baseline["total_code"] > quarantined_bytes
            else baseline["total_code"]
        )
        game_total_funcs = max(0, total_funcs - quarantined_total_funcs) if total_funcs > quarantined_total_funcs else total_funcs
        if engine_unit_funcs > 0 and catalog_game_bytes > 0:
            game_total_code = max(catalog_game_bytes, total_authored_bytes)
        else:
            game_total_code = max(baseline_game_code, catalog_game_bytes, total_authored_bytes)

    named_from_sym = sum(1 for n in sym_info["func_names"] if not AUTO_FUNC_RE.match(n))
    studio_named_from_sym = sum(1 for n in studio_sym_names if not AUTO_FUNC_RE.match(n))
    verified_studio_named = sum(
        1 for fn in verified_func_names
        if not AUTO_FUNC_RE.match(fn) and fn not in sym_info["sdk_names"] and fn not in engine_names
    )
    named_funcs = min(total_funcs, max(named_from_sym, verified_studio_named + quarantined_total_funcs))
    game_named_funcs = min(game_total_funcs, max(studio_named_from_sym, verified_studio_named))
    total_code = game_total_code

    # Readability & struct coverage
    src_debt = scan_source_debt(studio_c, scan_mod)
    struct_rows = scan_structs(studio_h)
    if not allow_wave_structs:
        for wrel, wname in scan_wave_structs(repo, studio_h):
            if is_exception_allowed(exceptions, "wave-struct-dup", wrel, wname):
                exceptions_applied += 1
                continue
            total_lint += 1
            lint_by_rule["wave-struct-dup"] = lint_by_rule.get("wave-struct-dup", 0) + 1
            all_diagnostics.append((wrel, 1, "wave-struct-dup", wname))

    # Repo-level Q5 header dupes, Q6 symbol bijection collisions, Q10 dirty header comments
    for hrel, hln, hrule, hdetail in shared_hdr_dups:
        if is_exception_allowed(exceptions, hrule, hrel, hdetail):
            exceptions_applied += 1
            continue
        total_lint += 1
        lint_by_rule[hrule] = lint_by_rule.get(hrule, 0) + 1
        all_diagnostics.append((hrel, hln, hrule, hdetail))

    for cname, caddrs in sym_info.get("name_collisions", []):
        cdetail = f"{cname} -> {', '.join(f'0x{a:X}' for a in caddrs[:4])}"
        if is_exception_allowed(exceptions, "symbol-collision", "config/symbol_addrs.txt", cname):
            exceptions_applied += 1
            continue
        total_lint += 1
        lint_by_rule["symbol-collision"] = lint_by_rule.get("symbol-collision", 0) + 1
        all_diagnostics.append(("config/symbol_addrs.txt", 1, "symbol-collision", cdetail))

    for hp in studio_h:
        hrel = hp.relative_to(repo).as_posix()
        for hln, hrule, hdetail in scan_dirty_comments(hp):
            if is_exception_allowed(exceptions, hrule, hrel, hdetail):
                exceptions_applied += 1
                continue
            total_lint += 1
            lint_by_rule[hrule] = lint_by_rule.get(hrule, 0) + 1
            all_diagnostics.append((hrel, hln, hrule, hdetail))
    data_map = sym_info["data_addr_to_name"]
    named_globals = sum(1 for n in data_map.values() if not AUTO_DATA_RE.match(n))
    total_globals = max(len(data_map), named_globals)
    total_struct_fields = sum(r["fields"] for r in struct_rows)
    named_struct_fields = sum(r["named_fields"] for r in struct_rows)
    todo_struct_fields = sum(int(r.get("todo_fields", 0)) for r in struct_rows)

    readability_measures = {
        "total_structs": len(struct_rows),
        "recovered_structs": sum(1 for r in struct_rows if r["named_fields"] == r["fields"] and int(r.get("todo_fields", 0)) == 0),
        "total_fields": total_struct_fields,
        "named_fields": named_struct_fields,
        "unnamed_fields": max(0, total_struct_fields - named_struct_fields),
        "todo_fields": todo_struct_fields,
        "padding_fields": sum(r["padding_fields"] for r in struct_rows),
        **src_debt,
        "total_globals": total_globals,
        "named_globals": named_globals,
    }

    nul_corrupt = scan_nul_corruption(repo)
    override_count, shadow_fn_count, trace_only_count, shadow_calls, shadow_mismatches = read_oracle_stats(repo)
    shadow_verified = shadow_calls > 0 and shadow_mismatches == 0

    total_units = max(len(authored_units) + (1 if sdk_unit_funcs > 0 else 0), 1)
    complete_units = sum(1 for u in authored_units if u["complete"])

    overall_measures = {
        "complete_code": game_verified_bytes,
        "complete_code_percent": round(pct(game_verified_bytes, total_code), 4),
        "complete_data": 0,
        "complete_data_percent": 0.0,
        "complete_units": complete_units,
        "fuzzy_match_percent": round(pct(game_verified_bytes, total_code), 4),
        "matched_code": game_verified_bytes,
        "matched_code_percent": round(pct(game_verified_bytes, total_code), 4),
        "matched_data": 0,
        "matched_data_percent": 0.0,
        "matched_functions": game_verified_funcs,
        "matched_functions_percent": round(pct(game_verified_funcs, max(total_funcs, 1)), 4),
        "named_code": 0,
        "named_functions": named_funcs,
        "oracle_verified_functions": override_count,
        "oracle_shadow_functions": shadow_fn_count,
        "oracle_trace_only_functions": trace_only_count,
        "oracle_shadow_calls": shadow_calls,
        "oracle_shadow_mismatches": shadow_mismatches,
        "shadow_verified": shadow_verified,
        "semantic_verified_code": game_verified_bytes,
        "semantic_verified_functions": game_verified_funcs,
        "total_code": total_code,
        "total_data": total_data,
        "total_functions": total_funcs,
        "total_units": total_units,
    }

    game_measures = {
        "complete_code": game_verified_bytes,
        "complete_code_percent": round(pct(game_verified_bytes, max(game_total_code, 1)), 4),
        "complete_data": 0,
        "complete_data_percent": 0.0,
        "complete_units": complete_units,
        "fuzzy_match_percent": round(pct(game_verified_bytes, max(game_total_code, 1)), 4),
        "matched_code": game_verified_bytes,
        "matched_code_percent": round(pct(game_verified_bytes, max(game_total_code, 1)), 4),
        "matched_data": 0,
        "matched_data_percent": 0.0,
        "matched_functions": game_verified_funcs,
        "matched_functions_percent": round(pct(game_verified_funcs, max(game_total_funcs, 1)), 4),
        "named_code": 0,
        "named_functions": game_named_funcs,
        "total_code": game_total_code,
        "total_data": total_data,
        "total_functions": game_total_funcs,
        "total_units": max(len(authored_units), 1),
    }

    sce_measures = {
        "complete_code": sdk_unit_bytes,
        "complete_code_percent": 100.0 if sdk_unit_funcs > 0 else 0.0,
        "complete_data": 0,
        "complete_data_percent": 0.0,
        "complete_units": 1 if sdk_unit_funcs > 0 else 0,
        "fuzzy_match_percent": 100.0 if sdk_unit_funcs > 0 else 0.0,
        "matched_code": sdk_unit_bytes,
        "matched_code_percent": 100.0 if sdk_unit_bytes > 0 else 0.0,
        "matched_data": 0,
        "matched_data_percent": 0.0,
        "matched_functions": sdk_unit_funcs,
        "matched_functions_percent": 100.0 if sdk_unit_funcs > 0 else 0.0,
        "named_code": 0,
        "named_functions": sdk_unit_funcs,
        "total_code": sdk_unit_bytes,
        "total_data": 0,
        "total_functions": sdk_unit_funcs,
        "total_units": 1 if sdk_unit_funcs > 0 else 0,
    }

    engine_measures = {
        "complete_code": engine_unit_bytes,
        "complete_code_percent": 100.0 if engine_unit_funcs > 0 else 0.0,
        "complete_data": 0,
        "complete_data_percent": 0.0,
        "complete_units": 1 if engine_unit_funcs > 0 else 0,
        "fuzzy_match_percent": 100.0 if engine_unit_funcs > 0 else 0.0,
        "matched_code": engine_unit_bytes,
        "matched_code_percent": 100.0 if engine_unit_bytes > 0 else 0.0,
        "matched_data": 0,
        "matched_data_percent": 0.0,
        "matched_functions": engine_unit_funcs,
        "matched_functions_percent": 100.0 if engine_unit_funcs > 0 else 0.0,
        "named_code": 0,
        "named_functions": engine_unit_funcs,
        "total_code": engine_unit_bytes,
        "total_data": 0,
        "total_functions": engine_unit_funcs,
        "total_units": 1 if engine_unit_funcs > 0 else 0,
    }

    units_out = list(authored_units)
    if engine_unit_funcs > 0:
        units_out.append({
            "category": "engine",
            "name": "engine/middleware_quarantined",
            "code_total": engine_unit_bytes,
            "code_matched": engine_unit_bytes,
            "code_named": engine_unit_bytes,
            "data_total": 0,
            "data_matched": 0,
            "functions_total": engine_unit_funcs,
            "functions_matched": engine_unit_funcs,
            "functions_named": engine_unit_funcs,
            "complete": True,
            "fuzzy": 100.0,
            "status": "Quarantined",
        })
    if sdk_unit_funcs > 0 or sdk_c:
        units_out.append({
            "category": "sce",
            "name": "sdk/quarantined",
            "code_total": sdk_unit_bytes,
            "code_matched": sdk_unit_bytes,
            "code_named": sdk_unit_bytes,
            "data_total": 0,
            "data_matched": 0,
            "functions_total": sdk_unit_funcs,
            "functions_matched": sdk_unit_funcs,
            "functions_named": sdk_unit_funcs,
            "complete": True,
            "fuzzy": 100.0,
            "status": "Quarantined",
        })

    if not units_out and total_code > 0:
        units_out.append({
            "category": "game",
            "name": "asm/unsplit",
            "code_total": total_code,
            "code_matched": 0,
            "code_named": 0,
            "data_total": total_data,
            "data_matched": 0,
            "functions_total": game_total_funcs,
            "functions_matched": 0,
            "functions_named": max(0, named_funcs - sdk_unit_funcs),
            "authored_functions": 0,
            "complete": False,
            "fuzzy": 0.0,
            "status": "ASM",
        })

    verified_pct = round(pct(game_verified_bytes, max(total_code, 1)), 2)
    clean_c_pct = round(pct(clean_files, max(len(studio_c), 1)) * (verified_pct / 100.0), 2) if studio_c else 0.0
    polish_measures = scan_polish_readiness(
        repo=repo,
        game_title=game_title,
        c_paths=studio_c,
        h_paths=studio_h,
        data_addr_to_name=data_map,
        clean_c_pct=clean_c_pct,
        verified_pct=verified_pct,
    )
    polish_measures["shadow_calls"] = shadow_calls
    polish_measures["shadow_mismatches"] = shadow_mismatches
    polish_measures["shadow_verified"] = shadow_verified

    top_unresolved_externs = [
        sym for sym, _ in sorted(unresolved_extern_counts.items(), key=lambda kv: (-kv[1], kv[0]))[:15]
    ]

    categories_out = [
        {"id": "game", "name": "Game", "measures": game_measures},
        {"id": "sce", "name": "SDK and runtime libraries", "measures": sce_measures},
    ]
    if engine_unit_funcs > 0:
        categories_out.append({"id": "engine", "name": "Engine and middleware libraries", "measures": engine_measures})
        overall_measures["engine_quarantined_functions"] = engine_unit_funcs
        overall_measures["engine_quarantined_code"] = engine_unit_bytes

    provenance_info = sym_info.get("provenance", {"tagged_symbols": 0, "untagged_named_symbols": 0, "by_source": {}})
    flag_by_rule = {
        "todo_fields": todo_struct_fields,
        "trace_only_overrides": trace_only_count,
        "untagged_provenance": int(provenance_info.get("untagged_named_symbols", 0)),
        "local_volatile": int(src_debt.get("local_volatile", 0)),
        "raw_case_labels": int(src_debt.get("raw_case_labels", 0)),
        "plain_pointer_casts": int(src_debt.get("plain_pointer_casts", 0)),
        "partial_files": partial_files,
    }
    flag_total = sum(flag_by_rule.values())
    standards_summary = {
        "version": STANDARDS_VERSION,
        "refuse_total": total_lint,
        "refuse_by_rule": dict(sorted(lint_by_rule.items())),
        "flag_total": flag_total,
        "flag_by_rule": flag_by_rule,
        "exceptions_applied": exceptions_applied,
        "provenance": provenance_info,
    }

    summary = {
        "game": game_title,
        "elf": binary_id,
        "platform": platform,
        "mode": mode,
        "verify": verify_label,
        "generated": datetime.datetime.now(datetime.timezone.utc).date().isoformat(),
        "measures": overall_measures,
        "categories": categories_out,
        "authored_c": {
            "files": len(studio_c),
            "sdk_files": len(sdk_c),
            "lines": total_lines,
            "functions": total_authored_funcs,
            "code_bytes": total_authored_bytes,
            "clean_files": clean_files,
            "partial_files": partial_files,
            "unresolved_extern_files": unresolved_extern_files,
            "unresolved_extern_unique": len(unresolved_extern_counts),
            "unresolved_externs_sample": top_unresolved_externs,
            "lint_findings": total_lint,
            "lint_by_rule": dict(sorted(lint_by_rule.items())),
            "nul_corrupt_files": len(nul_corrupt),
            "nul_corrupt_sample": nul_corrupt[:10],
        },
        "readability": readability_measures,
        "polish": polish_measures,
        "standards": standards_summary,
        "units": units_out,
    }

    if not args.dry_run:
        docs_progress = repo / "docs" / "progress"
        docs_progress.mkdir(parents=True, exist_ok=True)
        (docs_progress / "summary.json").write_text(json.dumps(summary, indent=1) + "\n", encoding="utf-8")

        readability_out = repo / "build" / "readability.json"
        readability_out.parent.mkdir(parents=True, exist_ok=True)
        readability_out.write_text(
            json.dumps(
                {
                    "measures": readability_measures,
                    "polish": polish_measures,
                    "standards": standards_summary,
                    "lint_by_rule": dict(sorted(lint_by_rule.items())),
                    "partial_files": partial_files,
                    "unresolved_extern_files": unresolved_extern_files,
                    "unresolved_extern_unique": len(unresolved_extern_counts),
                    "unresolved_externs_sample": top_unresolved_externs,
                    "structs": struct_rows,
                },
                indent=1,
            ) + "\n",
            encoding="utf-8",
        )

        badges = {
            "badge-code.json": badge_json("semantic code", pct(game_verified_bytes, max(total_code, 1))),
            "badge-functions.json": badge_json("semantic fns", pct(game_verified_funcs, max(total_funcs, 1))),
            "badge-named.json": badge_json("named symbols", pct(named_funcs, max(total_funcs, 1))),
            "badge-structs.json": badge_json(
                "structs", pct(readability_measures["recovered_structs"], max(readability_measures["total_structs"], 1))
            ),
        }
        for bname, bobj in badges.items():
            (docs_progress / bname).write_text(json.dumps(bobj, indent=1) + "\n", encoding="utf-8")

    dry_tag = " [DRY-RUN]" if args.dry_run else ""
    print(
        f"[semantic_verify]{dry_tag} {platform.upper()} '{game_title}' ({binary_id}) | "
        f"semantic={game_verified_funcs}/{total_funcs} fns ({pct(game_verified_bytes, max(total_code, 1)):.2f}%) | "
        f"game={game_verified_funcs}/{game_total_funcs} | named={named_funcs}/{total_funcs} | "
        f"sdk_quarantined={sdk_unit_funcs}"
        + (f" | engine_quarantined={engine_unit_funcs}" if engine_unit_funcs > 0 else "")
        + f" | clang_files={sum(1 for v in clang_ok_map.values() if v)}/{len(studio_c)} | "
        f"lint={total_lint} | oracle_overrides={override_count} (shadow_fns={shadow_fn_count}, trace_only={trace_only_count}) | "
        f"shadow_calls={shadow_calls} | shadow_mismatches={shadow_mismatches}"
    )
    print(
        f"[semantic_verify] standards={STANDARDS_VERSION} | refuse={total_lint} | flags={flag_total} "
        f"(todo={flag_by_rule['todo_fields']}, untagged_prov={flag_by_rule['untagged_provenance']}, "
        f"trace_only={flag_by_rule['trace_only_overrides']}, ptr_cast={flag_by_rule['plain_pointer_casts']}, "
        f"raw_case={flag_by_rule['raw_case_labels']}, local_vol={flag_by_rule['local_volatile']}) | "
        f"exceptions={exceptions_applied}"
    )
    if nul_corrupt:
        print(
            f"[semantic_verify][NUL-CORRUPT] {len(nul_corrupt)} file(s) contain NUL bytes "
            f"(possible NTFS/disk corruption): {', '.join(nul_corrupt[:8])}"
        )
    if override_count > 0 and shadow_calls == 0:
        print(
            "[semantic_verify] warning: oracle_overrides > 0 but shadow_calls == 0 "
            "(build/semantic_verify_report.json missing or empty; run Stage 4 -DVERIFY_SEMANTIC=1 harness)"
        )
    print(
        f"[semantic_verify] polish={polish_measures['percent']:.1f}% "
        f"(gates={polish_measures['gates_passed']}/{polish_measures['gates_total']}, "
        f"hex_glb={polish_measures['hex_globals']}, hex_fn={polish_measures['hex_func_refs']}, "
        f"ptr_cast={polish_measures['ptr_cast_helpers']}, oversized={polish_measures['oversized_files']}, "
        f"export={'yes' if polish_measures['export_ready'] else 'no'}, "
        f"todo_fields={todo_struct_fields})"
    )
    if total_lint > 0:
        breakdown = ", ".join(f"{k}={v}" for k, v in sorted(lint_by_rule.items()))
        print(f"[semantic_verify] lint_by_rule: {breakdown} (partial_files={partial_files})")
        if args.max_diagnostics > 0 and all_diagnostics:
            shown = all_diagnostics[: args.max_diagnostics]
            for drel, dln, drule, ddetail in shown:
                hint = RULE_FIX_HINTS.get(drule, "Fix the violation or document an audited exception in config/verify_exceptions.json.")
                print(f"  [REFUSE] {drel}:{dln} ({drule}): {ddetail} -> {hint}")
            if len(all_diagnostics) > len(shown):
                print(f"  ... ({len(all_diagnostics) - len(shown)} more REFUSE finding(s) omitted; pass --max-diagnostics N)")
    if unresolved_extern_files > 0:
        sample = ", ".join(top_unresolved_externs[:8])
        print(
            f"[semantic_verify] unresolved_externs: {len(unresolved_extern_counts)} unique across "
            f"{unresolved_extern_files} files (sample: {sample})"
        )

    if args.json_summary:
        js = {
            "game": game_title,
            "platform": platform,
            "standards_version": STANDARDS_VERSION,
            "complete_code_percent": round(pct(game_verified_bytes, max(total_code, 1)), 2),
            "polish_percent": polish_measures["percent"],
            "refuse_total": total_lint,
            "refuse_by_rule": dict(sorted(lint_by_rule.items())),
            "flag_total": flag_total,
            "flag_by_rule": flag_by_rule,
            "exceptions_applied": exceptions_applied,
            "clang_ok": sum(1 for v in clang_ok_map.values() if v),
            "clang_total": len(studio_c),
            "clang_skipped": bool(args.skip_clang),
            "shadow_calls": shadow_calls,
            "shadow_mismatches": shadow_mismatches,
            "nul_corrupt_files": len(nul_corrupt),
        }
        print("JSON_SUMMARY: " + json.dumps(js))

    if not args.dry_run and args.observer and OBSERVER_SCRIPT.is_file():
        subprocess.call([
            sys.executable,
            str(OBSERVER_SCRIPT),
            "--platform",
            platform,
            "--game",
            game_title,
            "--status",
            f"Semantic {pct(game_verified_bytes, max(total_code, 1)):.1f}% · {override_count} oracle overrides",
        ])

    strict_ok = (total_lint == 0 and all(clang_ok_map.values()) and len(nul_corrupt) == 0)
    shadow_ok = (override_count == 0) or (shadow_calls > 0 and shadow_mismatches == 0)
    if args.require_shadow and not shadow_ok:
        return 1
    if args.require_polish and (not polish_measures["ready"] or not strict_ok):
        return 1
    return 0 if strict_ok else (1 if args.strict else 0)


if __name__ == "__main__":
    raise SystemExit(main())
