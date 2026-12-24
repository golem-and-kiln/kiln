#!/usr/bin/env python3
"""Non-destructive Wii U RPX/RPL Inspector & Symbol Intake (`wiiu_rpx_inspector.py`).

Parses ELF32 big-endian PowerPC Espresso RPX/RPL executables, decompresses
`SHF_RPL_ZLIB` (`0x08000000`) sections strictly in memory, lists Cafe OS
`.fimport_*` / `.dimport_*` libraries, computes executable/data sizes and SHA-256,
and optionally emits `docs/rpx_inspect.json`, `docs/elf_summary.json`, and
`config/symbol_addrs.txt` into a target `semantic/<Game>/decomp` directory.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import struct
import sys
import zlib
from pathlib import Path
from typing import Any

SHF_ALLOC = 0x2
SHF_EXECINSTR = 0x4
SHF_RPL_ZLIB = 0x08000000
SHT_SYMTAB = 2
SHT_NOBITS = 8
STT_OBJECT = 1
STT_FUNC = 2

SANITIZE_RE = re.compile(r"[^A-Za-z0-9_]")


def _read_cstr(buf: bytes, off: int) -> str:
    if off < 0 or off >= len(buf):
        return ""
    end = buf.find(b"\x00", off)
    return buf[off : end if end != -1 else len(buf)].decode("latin1", errors="replace")


def _try_load_demangler(extra_dir: Path | None) -> Any | None:
    candidates: list[Path] = []
    if extra_dir is not None:
        candidates.append(extra_dir)
    here = Path(__file__).resolve().parent
    candidates.append(here)
    for cand in candidates:
        if (cand / "ghs_demangle.py").is_file():
            sys.path.insert(0, str(cand))
            try:
                import ghs_demangle  # type: ignore
                return ghs_demangle
            except Exception:
                return None
    return None


def inspect_rpx(rpx_path: Path, demangler: Any | None = None) -> tuple[dict[str, Any], list[tuple[int, int, str, str]]]:
    data = rpx_path.read_bytes()
    if len(data) < 52 or data[:4] != b"\x7fELF" or data[4] != 1 or data[5] != 2:
        raise ValueError(f"Not a valid ELF32 big-endian Wii U RPX/RPL: {rpx_path}")

    rpx_sha = hashlib.sha256(data).hexdigest()
    e_shoff = struct.unpack_from(">I", data, 32)[0]
    e_shentsize, e_shnum, e_shstrndx = struct.unpack_from(">HHH", data, 46)

    shdrs: list[dict[str, Any]] = []
    for i in range(e_shnum):
        off = e_shoff + i * e_shentsize
        sh_name, sh_type, sh_flags, sh_addr, sh_offset, sh_size, sh_link, sh_info, sh_addralign, sh_entsize = (
            struct.unpack_from(">10I", data, off)
        )
        shdrs.append({
            "index": i,
            "name_off": sh_name,
            "type": sh_type,
            "flags": sh_flags,
            "addr": sh_addr,
            "offset": sh_offset,
            "size": sh_size,
            "link": sh_link,
            "info": sh_info,
            "align": sh_addralign,
            "entsize": sh_entsize,
        })

    def sec_bytes(sh: dict[str, Any]) -> bytes:
        if sh["type"] == SHT_NOBITS or sh["size"] == 0:
            return b""
        raw = data[sh["offset"] : sh["offset"] + sh["size"]]
        if sh["flags"] & SHF_RPL_ZLIB:
            return zlib.decompress(raw[4:])
        return raw

    shstr = sec_bytes(shdrs[e_shstrndx]) if e_shstrndx < len(shdrs) else b""
    total_code = 0
    total_data = 0
    sections_out: list[dict[str, Any]] = []
    fimports: dict[str, int] = {}
    dimports: dict[str, int] = {}

    for sh in shdrs:
        name = _read_cstr(shstr, sh["name_off"])
        sh["name"] = name
        if sh["flags"] & SHF_RPL_ZLIB and sh["size"] >= 4:
            uncomp_sz = struct.unpack_from(">I", data, sh["offset"])[0]
        else:
            uncomp_sz = sh["size"]
        if not name:
            continue
        if (sh["flags"] & SHF_EXECINSTR) and not name.startswith(".fimport_"):
            total_code += uncomp_sz
        elif (sh["flags"] & SHF_ALLOC) and not (sh["flags"] & SHF_EXECINSTR) and not name.startswith(".dimport_"):
            total_data += uncomp_sz
        flags_str = "".join([
            "A" if sh["flags"] & SHF_ALLOC else "",
            "X" if sh["flags"] & SHF_EXECINSTR else "",
            "Z" if sh["flags"] & SHF_RPL_ZLIB else "",
        ])
        sections_out.append({
            "name": name,
            "addr": f"0x{sh['addr']:08X}",
            "size": uncomp_sz,
            "flags": flags_str,
            "type": sh["type"],
        })
        if name.startswith(".fimport_"):
            fimports[name[len(".fimport_") :]] = uncomp_sz // 8
        elif name.startswith(".dimport_"):
            dimports[name[len(".dimport_") :]] = uncomp_sz // 8

    funcs: list[tuple[int, int, str, str]] = []
    obj_count = 0
    demangled_ok = 0
    demangled_fail = 0
    seen_addrs: set[int] = set()

    sym_sh = next((s for s in shdrs if s["type"] == SHT_SYMTAB), None)
    if sym_sh is not None and sym_sh["link"] < len(shdrs):
        symtab = sec_bytes(sym_sh)
        strtab = sec_bytes(shdrs[sym_sh["link"]])
        entsize = sym_sh["entsize"] or 16
        n_syms = len(symtab) // entsize
        for i in range(n_syms):
            st_name, st_value, st_size, st_info, _st_other, st_shndx = struct.unpack_from(
                ">IIIBBH", symtab, i * entsize
            )
            stype = st_info & 0xF
            if st_shndx == 0 or st_value == 0:
                continue
            shname = shdrs[st_shndx]["name"] if st_shndx < len(shdrs) else ""
            if shname.startswith(".fimport_") or shname.startswith(".dimport_"):
                continue
            name = _read_cstr(strtab, st_name)
            if not name or name.startswith("$"):
                continue
            if stype == STT_FUNC:
                if st_value in seen_addrs:
                    continue
                seen_addrs.add(st_value)
                dem = name
                if demangler is not None:
                    try:
                        res = demangler.demangle(name)
                        if res:
                            dem = res
                            demangled_ok += 1
                    except Exception:
                        demangled_fail += 1
                funcs.append((st_value, st_size, name, dem))
            elif stype == STT_OBJECT:
                obj_count += 1

    funcs.sort(key=lambda item: item[0])
    summary: dict[str, Any] = {
        "rpx_name": rpx_path.name,
        "rpx_sha256": rpx_sha,
        "file_size_bytes": len(data),
        "arch": "powerpc-espresso-be32",
        "total_code": total_code,
        "total_data": total_data,
        "total_functions": len(funcs),
        "named_functions": len(funcs),
        "total_objects": obj_count,
        "demangled_ok": demangled_ok,
        "demangled_fail": demangled_fail,
        "fimport_libraries": dict(sorted(fimports.items())),
        "dimport_libraries": dict(sorted(dimports.items())),
        "sections": sections_out,
    }
    return summary, funcs


def write_outputs(out_dir: Path, summary: dict[str, Any], funcs: list[tuple[int, int, str, str]]) -> None:
    docs_dir = out_dir / "docs"
    cfg_dir = out_dir / "config"
    docs_dir.mkdir(parents=True, exist_ok=True)
    cfg_dir.mkdir(parents=True, exist_ok=True)

    (docs_dir / "rpx_inspect.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    elf_summary = {
        "elf_name": summary["rpx_name"],
        "sha256": summary["rpx_sha256"],
        "arch": "PowerPC Espresso (Wii U ELF32 Big-Endian)",
        "size_bytes": summary["file_size_bytes"],
        "sections": summary["sections"],
        "estimated_functions": summary["total_functions"],
        "total_code_bytes": summary["total_code"],
        "total_data_bytes": summary["total_data"],
    }
    (docs_dir / "elf_summary.json").write_text(json.dumps(elf_summary, indent=2) + "\n", encoding="utf-8")

    used_names: set[str] = set()
    lines = [
        f"// {summary.get('game', summary['rpx_name'])} — Wii U RPX symbols recovered from .symtab",
        f"// RPX SHA-256: {summary['rpx_sha256']}",
        "",
    ]
    for addr, sz, mangled, dem in funcs:
        ident = SANITIZE_RE.sub("_", mangled).strip("_")
        if not ident or ident[0].isdigit():
            ident = "fn_" + ident
        if ident in used_names:
            ident = f"{ident}_{addr:08X}"
        used_names.add(ident)
        clean_dem = dem.replace("\n", " ").replace("*/", "* /")[:140]
        lines.append(f"{ident} = 0x{addr:08X}; // type:func size:0x{sz:X} dem:{clean_dem}")
    (cfg_dir / "symbol_addrs.txt").write_text("\n".join(lines) + "\n", encoding="utf-8")


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("rpx_path", type=Path, help="Path to read-only Wii U .rpx / .rpl file")
    ap.add_argument("--out-dir", type=Path, default=None, help="Optional semantic/<Game>/decomp directory to write outputs")
    ap.add_argument("--game", default=None, help="Optional game title metadata")
    ap.add_argument("--binary-id", default=None, help="Optional title/update ID metadata")
    ap.add_argument("--demangler-dir", type=Path, default=None, help="Optional folder containing ghs_demangle.py")
    args = ap.parse_args()

    rpx = args.rpx_path.resolve()
    if not rpx.is_file():
        print(f"error: RPX file not found: {rpx}", file=sys.stderr)
        return 2

    demangler = _try_load_demangler(args.demangler_dir)
    summary, funcs = inspect_rpx(rpx, demangler=demangler)
    if args.game:
        summary["game"] = args.game
    if args.binary_id:
        summary["binary_id"] = args.binary_id

    if args.out_dir is not None:
        write_outputs(args.out_dir.resolve(), summary, funcs)
        print(
            f"[wiiu_rpx_inspector] wrote docs/rpx_inspect.json, docs/elf_summary.json, config/symbol_addrs.txt "
            f"| code={summary['total_code']:,}B funcs={summary['total_functions']:,} "
            f"fimports={len(summary['fimport_libraries'])} libs"
        )
    else:
        compact = {k: v for k, v in summary.items() if k != "sections"}
        compact["section_count"] = len(summary["sections"])
        print(json.dumps(compact, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
