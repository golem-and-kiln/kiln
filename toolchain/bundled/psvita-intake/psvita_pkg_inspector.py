#!/usr/bin/env python3
"""Non-destructive PS Vita Package & SELF Inspector (`psvita_pkg_inspector.py`).

Parses PS Vita `.zip` / `.vpk` archives or extracted game directories strictly
read-only, reads `sce_sys/param.sfo` (preferring `app/<TITLE_ID>/` over DLC),
catalogs `addcont/` DLC packs, classifies `eboot.bin` / `*.suprx` / `*.skprx` /
`*.self` headers (`SCE\0` SELF/FSELF vs plain ARMv7 little-endian ELF32),
detects NoNpDrm (`sce_pfs/`, `work.bin`) encryption, and optionally emits
`docs/vita_inspect.json` and `docs/elf_summary.json`.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import struct
import sys
import zipfile
from pathlib import Path
from typing import Any

SHF_ALLOC = 0x2
SHF_EXECINSTR = 0x4
SHT_SYMTAB = 2
SHT_NOBITS = 8
STT_FUNC = 2


def parse_param_sfo(data: bytes) -> dict[str, Any]:
    if len(data) < 20 or data[:4] != b"\x00PSF":
        return {}
    _ver, key_table_off, data_table_off, entry_count = struct.unpack_from("<IIII", data, 4)
    result: dict[str, Any] = {}
    for i in range(entry_count):
        base = 20 + i * 16
        if base + 16 > len(data):
            break
        key_off, data_fmt, data_len, _data_max, data_off = struct.unpack_from("<HHIII", data, base)
        k_start = key_table_off + key_off
        k_end = data.find(b"\x00", k_start)
        if k_start >= len(data) or k_end == -1:
            continue
        key = data[k_start:k_end].decode("utf-8", errors="replace")
        v_start = data_table_off + data_off
        raw_val = data[v_start : v_start + data_len]
        if data_fmt == 0x0404 and len(raw_val) >= 4:
            result[key] = struct.unpack_from("<I", raw_val, 0)[0]
        elif data_fmt in (0x0204, 0x0004):
            result[key] = raw_val.rstrip(b"\x00").decode("utf-8", errors="replace")
        else:
            result[key] = raw_val.hex()
    return result


def _read_cstr(buf: bytes, off: int) -> str:
    if off < 0 or off >= len(buf):
        return ""
    end = buf.find(b"\x00", off)
    return buf[off : end if end != -1 else len(buf)].decode("latin1", errors="replace")


def parse_elf32_le(data: bytes) -> dict[str, Any]:
    if len(data) < 52 or data[:4] != b"\x7fELF" or data[4] != 1 or data[5] != 1:
        return {}
    e_type, e_machine, _e_ver, e_entry, _e_phoff, e_shoff, e_flags = struct.unpack_from("<HHIIIII", data, 16)
    _e_ehsize, _e_phentsize, _e_phnum, e_shentsize, e_shnum, e_shstrndx = struct.unpack_from("<HHHHHH", data, 40)

    total_code = 0
    total_data = 0
    func_count = 0
    sections: list[dict[str, Any]] = []

    if e_shoff > 0 and e_shnum > 0 and e_shoff + e_shnum * e_shentsize <= len(data):
        shdrs = [struct.unpack_from("<10I", data, e_shoff + i * e_shentsize) for i in range(e_shnum)]
        shstr = b""
        if e_shstrndx < len(shdrs):
            _, _, _, _, sh_off, sh_sz, _, _, _, _ = shdrs[e_shstrndx]
            shstr = data[sh_off : sh_off + sh_sz]
        for sh_name, sh_type, sh_flags, sh_addr, sh_off, sh_sz, _sh_link, _sh_info, _align, sh_ent in shdrs:
            name = _read_cstr(shstr, sh_name)
            if name:
                if sh_flags & SHF_EXECINSTR:
                    total_code += sh_sz
                elif (sh_flags & SHF_ALLOC) and sh_type != SHT_NOBITS:
                    total_data += sh_sz
                sections.append({
                    "name": name,
                    "addr": f"0x{sh_addr:08X}",
                    "size": sh_sz,
                    "flags": ("A" if sh_flags & SHF_ALLOC else "") + ("X" if sh_flags & SHF_EXECINSTR else ""),
                })
            if sh_type == SHT_SYMTAB and sh_ent >= 16:
                for pos in range(sh_off, sh_off + sh_sz, sh_ent):
                    if pos + 16 <= len(data) and (data[pos + 12] & 0x0F) == STT_FUNC:
                        func_count += 1

    return {
        "elf_type": e_type,
        "machine": e_machine,
        "entry": f"0x{e_entry:08X}",
        "flags": f"0x{e_flags:08X}",
        "code_bytes": total_code,
        "data_bytes": total_data,
        "symtab_func_count": func_count,
        "section_count": len(sections),
        "sections": sections,
    }


def classify_vita_module(data: bytes) -> dict[str, Any]:
    if data[:4] == b"SCE\x00":
        header_type = struct.unpack_from("<I", data, 4)[0] if len(data) >= 8 else 0
        key_rev = struct.unpack_from("<H", data, 8)[0] if len(data) >= 10 else 0
        file_len = struct.unpack_from("<Q", data, 0x10)[0] if len(data) >= 0x18 else len(data)
        return {
            "format": "VITA_SELF",
            "magic": "SCE\\0",
            "encrypted": True,
            "self_type": header_type,
            "key_rev": key_rev,
            "declared_size": file_len,
            "size": len(data),
        }
    if data[:4] == b"\x7fELF":
        return {
            "format": "ELF32_LE_ARM",
            "magic": "ELF",
            "encrypted": False,
            "size": len(data),
            "elf": parse_elf32_le(data),
        }
    return {
        "format": "UNKNOWN",
        "magic": data[:4].hex(),
        "encrypted": False,
        "size": len(data),
    }


def _collect_entries(pkg_path: Path) -> tuple[str, list[tuple[str, int]], Any]:
    if pkg_path.is_dir():
        entries: list[tuple[str, int]] = []
        for p in sorted(pkg_path.rglob("*")):
            if p.is_file():
                rel = p.relative_to(pkg_path).as_posix()
                entries.append((rel, p.stat().st_size))
        return "FOLDER", entries, lambda rel: (pkg_path / rel).read_bytes()

    if zipfile.is_zipfile(pkg_path):
        zf = zipfile.ZipFile(pkg_path, "r")
        kind = "VPK" if pkg_path.suffix.lower() == ".vpk" else "ZIP"
        entries = [(zi.filename, zi.file_size) for zi in zf.infolist() if not zi.is_dir()]
        return kind, entries, lambda rel: zf.read(rel)

    raise ValueError(f"Unsupported PS Vita package (expected .zip, .vpk, or folder): {pkg_path}")


def inspect_vita_pkg(pkg_path: Path) -> dict[str, Any]:
    kind, entries, read_fn = _collect_entries(pkg_path)
    norm_entries = [(n.replace("\\", "/"), sz) for n, sz in entries]
    lower_map = {n.lower(): n for n, _ in norm_entries}

    # Pick main app PARAM.SFO (prefer app/<TITLE_ID>/sce_sys/param.sfo over addcont/ DLC)
    sfo_candidates = [n for n, _ in norm_entries if n.lower().endswith("sce_sys/param.sfo")]
    app_sfos = [n for n in sfo_candidates if n.lower().startswith("app/")]
    root_sfos = [n for n in sfo_candidates if n.lower() == "sce_sys/param.sfo"]
    main_sfo_path = app_sfos[0] if app_sfos else (root_sfos[0] if root_sfos else (sfo_candidates[0] if sfo_candidates else None))

    param_sfo: dict[str, Any] = {}
    if main_sfo_path:
        param_sfo = parse_param_sfo(read_fn(main_sfo_path))

    # Detect NoNpDrm / PFS artifacts
    has_sce_pfs = any("/sce_pfs/" in f"/{n.lower()}" for n, _ in norm_entries)
    has_work_bin = any(n.lower().endswith("/work.bin") or n.lower() == "work.bin" for n, _ in norm_entries)
    is_nonpdrm = has_sce_pfs or has_work_bin

    # List addcont DLC packs
    dlc_packs: list[dict[str, Any]] = []
    seen_dlc: set[str] = set()
    for n, _ in norm_entries:
        parts = n.split("/")
        if len(parts) >= 3 and parts[0].lower() == "addcont":
            key = f"{parts[1]}/{parts[2]}"
            if key not in seen_dlc:
                seen_dlc.add(key)
                dlc_sfo_rel = f"addcont/{key}/sce_sys/param.sfo"
                dlc_sfo = parse_param_sfo(read_fn(lower_map[dlc_sfo_rel.lower()])) if dlc_sfo_rel.lower() in lower_map else {}
                dlc_packs.append({
                    "title_id": parts[1],
                    "content_dir": parts[2],
                    "title": dlc_sfo.get("TITLE", ""),
                    "content_id": dlc_sfo.get("CONTENT_ID", ""),
                })

    # Classify eboot.bin and modules
    modules: list[dict[str, Any]] = []
    for n, sz in sorted(norm_entries, key=lambda x: x[0].lower()):
        nl = n.lower()
        if nl.endswith(("eboot.bin", ".suprx", ".skprx", ".self")):
            blob = read_fn(n)
            info = classify_vita_module(blob)
            info["path"] = n
            info["size"] = sz
            info["sha256"] = hashlib.sha256(blob).hexdigest()
            modules.append(info)

    total_bytes = sum(sz for _, sz in norm_entries)
    src_size = pkg_path.stat().st_size if pkg_path.is_file() else total_bytes

    return {
        "platform": "psvita",
        "source_path": str(pkg_path),
        "container": kind,
        "source_size_bytes": src_size,
        "uncompressed_total_bytes": total_bytes,
        "total_file_count": len(norm_entries),
        "param_sfo_path": main_sfo_path,
        "param_sfo": param_sfo,
        "title_id": param_sfo.get("TITLE_ID", ""),
        "title": param_sfo.get("TITLE", ""),
        "app_ver": param_sfo.get("APP_VER", ""),
        "psp2_system_ver": param_sfo.get("PSP2_DISP_VER", ""),
        "content_id": param_sfo.get("CONTENT_ID", ""),
        "nonpdrm_encrypted": is_nonpdrm,
        "has_sce_pfs": has_sce_pfs,
        "has_work_bin": has_work_bin,
        "dlc_packs": dlc_packs,
        "modules": modules,
    }


def build_elf_summary(report: dict[str, Any]) -> dict[str, Any]:
    eboot = next(
        (m for m in report["modules"] if m["path"].lower().endswith("eboot.bin")),
        report["modules"][0] if report["modules"] else None,
    )
    elf_info = eboot.get("elf", {}) if eboot else {}
    return {
        "platform": "psvita",
        "elf": eboot["path"] if eboot else "",
        "title_id": report.get("title_id", ""),
        "title": report.get("title", ""),
        "container": report.get("container", ""),
        "nonpdrm_encrypted": report.get("nonpdrm_encrypted", False),
        "encrypted": bool(eboot.get("encrypted", False)) if eboot else False,
        "format": eboot.get("format", "") if eboot else "",
        "code_bytes": elf_info.get("code_bytes", 0),
        "data_bytes": elf_info.get("data_bytes", 0),
        "symtab_func_count": elf_info.get("symtab_func_count", 0),
        "module_count": len(report["modules"]),
    }


def main() -> int:
    ap = argparse.ArgumentParser(description="Non-destructive PS Vita Package (.zip/.vpk/folder) Inspector")
    ap.add_argument("package", type=Path, help="Path to PS Vita .zip, .vpk, or extracted folder (read-only)")
    ap.add_argument("--out-decomp", type=Path, default=None, help="Emit docs/vita_inspect.json and docs/elf_summary.json here")
    ap.add_argument("--json", action="store_true", help="Print full JSON report to stdout")
    args = ap.parse_args()

    if not args.package.exists():
        print(f"[error] Path not found: {args.package}", file=sys.stderr)
        return 1

    report = inspect_vita_pkg(args.package)
    elf_summary = build_elf_summary(report)

    if args.out_decomp is not None:
        docs_dir = args.out_decomp / "docs"
        docs_dir.mkdir(parents=True, exist_ok=True)
        (docs_dir / "vita_inspect.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
        (docs_dir / "elf_summary.json").write_text(json.dumps(elf_summary, indent=2), encoding="utf-8")

    if args.json:
        print(json.dumps(report, indent=2))
    else:
        print(f"Title:        {report['title'] or '(unknown)'}")
        print(f"Title ID:     {report['title_id'] or '(unknown)'}  (v{report['app_ver'] or '?'}, FW {report['psp2_system_ver'] or '?'})")
        print(f"Container:    {report['container']} ({report['total_file_count']} files, {report['uncompressed_total_bytes']:,} bytes uncompressed)")
        print(f"NoNpDrm/PFS:  {'Yes (encrypted retail dump)' if report['nonpdrm_encrypted'] else 'No (decrypted/VPK/FSELF)'}")
        print(f"DLC Packs:    {len(report['dlc_packs'])}")
        for dlc in report["dlc_packs"]:
            print(f"  - {dlc['title_id']}/{dlc['content_dir']} ({dlc['title'] or dlc['content_id']})")
        print(f"Modules:      {len(report['modules'])}")
        for mod in report["modules"]:
            tag = "encrypted SELF" if mod.get("encrypted") else mod["format"]
            print(f"  - {mod['path']} ({mod['size']:,} bytes, {tag})")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
