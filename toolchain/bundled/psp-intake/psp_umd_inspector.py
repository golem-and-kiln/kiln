#!/usr/bin/env python3
"""Non-destructive PSP UMD/CSO Inspector & Symbol Intake (`psp_umd_inspector.py`).

Parses PSP `.cso` (`CISO` v1/v2 compressed ISO) and raw `.iso` UMD images strictly
read-only, reads the ISO9660 filesystem and `PSP_GAME/PARAM.SFO`, classifies
`EBOOT.BIN` / `BOOT.BIN` / `*.PRX` executables (`~PSP` encrypted PRX vs plain
MIPS little-endian ELF32), and optionally emits `docs/umd_inspect.json` and
`docs/elf_summary.json` into a target `semantic/<Game>/decomp` directory.

Optionally expands a `.cso` image to a raw `.iso` via `--decompress-iso <out.iso>`
without modifying the source `.cso`.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import struct
import sys
import zlib
from pathlib import Path
from typing import Any, BinaryIO

SECTOR_SIZE = 2048
SHF_ALLOC = 0x2
SHF_EXECINSTR = 0x4
SHT_SYMTAB = 2
SHT_NOBITS = 8
STT_FUNC = 2


class UmdReader:
    """Random-access read-only reader over a raw `.iso` or compressed `.cso` image."""

    def __init__(self, path: Path) -> None:
        self.path = path
        self.fp: BinaryIO = path.open("rb")
        self.is_cso = False
        self.version = 0
        self.block_size = SECTOR_SIZE
        self.align = 0
        self.total_bytes = 0
        self.num_blocks = 0
        self.index: list[int] = []

        magic = self.fp.read(4)
        if magic == b"CISO":
            self.is_cso = True
            hdr = self.fp.read(20)
            if len(hdr) < 20:
                raise ValueError(f"Truncated CISO header: {path}")
            _hdr_size, total_bytes, block_size, version, align = struct.unpack("<IQIBB2x", hdr)
            if block_size == 0:
                raise ValueError(f"Invalid CISO block size 0: {path}")
            self.total_bytes = total_bytes
            self.block_size = block_size
            self.version = version
            self.align = align
            self.num_blocks = (total_bytes + block_size - 1) // block_size
            raw_idx = self.fp.read((self.num_blocks + 1) * 4)
            if len(raw_idx) < (self.num_blocks + 1) * 4:
                raise ValueError(f"Truncated CISO block index table: {path}")
            self.index = list(struct.unpack(f"<{self.num_blocks + 1}I", raw_idx))
        else:
            self.fp.seek(0, 2)
            self.total_bytes = self.fp.tell()
            self.fp.seek(0)

    def close(self) -> None:
        self.fp.close()

    def __enter__(self) -> "UmdReader":
        return self

    def __exit__(self, *_: Any) -> None:
        self.close()

    def _read_cso_block(self, blk_idx: int) -> bytes:
        entry = self.index[blk_idx]
        nxt = self.index[blk_idx + 1]
        plain = bool(entry & 0x80000000)
        offset = (entry & 0x7FFFFFFF) << self.align
        end_offset = (nxt & 0x7FFFFFFF) << self.align
        size = end_offset - offset
        self.fp.seek(offset)
        raw = self.fp.read(size)
        if plain:
            return raw[: self.block_size].ljust(self.block_size, b"\x00")
        if self.version == 2 and (entry & 0x80000000):
            # v2 uses top bit to mark plain/lz4; handled conservatively above
            return raw[: self.block_size]
        # Standard CSO v1 uses raw deflate (-zlib.MAX_WBITS)
        try:
            data = zlib.decompress(raw, -zlib.MAX_WBITS)
        except zlib.error:
            data = zlib.decompress(raw)
        return data[: self.block_size]

    def read_at(self, offset: int, size: int) -> bytes:
        if offset < 0 or size <= 0 or offset >= self.total_bytes:
            return b""
        size = min(size, self.total_bytes - offset)
        if not self.is_cso:
            self.fp.seek(offset)
            return self.fp.read(size)

        out = bytearray()
        cur = offset
        remaining = size
        while remaining > 0:
            blk = cur // self.block_size
            if blk >= self.num_blocks:
                break
            in_blk = cur % self.block_size
            block_data = self._read_cso_block(blk)
            take = min(remaining, len(block_data) - in_blk)
            if take <= 0:
                break
            out.extend(block_data[in_blk : in_blk + take])
            cur += take
            remaining -= take
        return bytes(out)

    def decompress_to_iso(self, out_iso: Path) -> int:
        if not self.is_cso:
            raise ValueError("Source image is already uncompressed (not CISO).")
        out_iso.parent.mkdir(parents=True, exist_ok=True)
        written = 0
        with out_iso.open("wb") as dst:
            for blk in range(self.num_blocks):
                data = self._read_cso_block(blk)
                if written + len(data) > self.total_bytes:
                    data = data[: self.total_bytes - written]
                dst.write(data)
                written += len(data)
        return written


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
        shdrs = []
        for i in range(e_shnum):
            off = e_shoff + i * e_shentsize
            vals = struct.unpack_from("<10I", data, off)
            shdrs.append(vals)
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
                    if pos + 16 <= len(data):
                        st_info = data[pos + 12]
                        if (st_info & 0x0F) == STT_FUNC:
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


def classify_psp_binary(data: bytes) -> dict[str, Any]:
    head = data[:16]
    if data[:4] == b"~PSP":
        mod_name = data[0x0A:0x26].split(b"\x00", 1)[0].decode("latin1", errors="replace")
        return {
            "format": "PSP_PRX_ENCRYPTED",
            "magic": "~PSP",
            "encrypted": True,
            "module_name": mod_name,
            "size": len(data),
        }
    if data[:4] == b"\x7fELF":
        return {
            "format": "ELF32_LE",
            "magic": "ELF",
            "encrypted": False,
            "size": len(data),
            "elf": parse_elf32_le(data),
        }
    return {
        "format": "UNKNOWN",
        "magic": head[:4].hex(),
        "encrypted": False,
        "size": len(data),
    }


def _iter_iso_dir(umd: UmdReader, lba: int, dir_size: int) -> list[dict[str, Any]]:
    raw = umd.read_at(lba * SECTOR_SIZE, dir_size)
    entries: list[dict[str, Any]] = []
    pos = 0
    while pos < len(raw):
        rec_len = raw[pos]
        if rec_len == 0:
            next_sector = ((pos // SECTOR_SIZE) + 1) * SECTOR_SIZE
            if next_sector <= pos:
                break
            pos = next_sector
            continue
        if pos + rec_len > len(raw) or rec_len < 34:
            break
        rec = raw[pos : pos + rec_len]
        ext_lba = struct.unpack_from("<I", rec, 2)[0]
        data_len = struct.unpack_from("<I", rec, 10)[0]
        flags = rec[25]
        name_len = rec[32]
        name_raw = rec[33 : 33 + name_len]
        if name_raw not in (b"\x00", b"\x01"):
            name = name_raw.decode("latin1", errors="replace").split(";", 1)[0]
            entries.append({
                "name": name,
                "lba": ext_lba,
                "size": data_len,
                "is_dir": bool(flags & 0x02),
            })
        pos += rec_len
    return entries


def inspect_umd(umd_path: Path) -> dict[str, Any]:
    sha_prefix = hashlib.sha256()
    with umd_path.open("rb") as f:
        sha_prefix.update(f.read(4 * 1024 * 1024))

    with UmdReader(umd_path) as umd:
        pvd = umd.read_at(16 * SECTOR_SIZE, SECTOR_SIZE)
        if len(pvd) < 190 or pvd[0] != 1 or pvd[1:6] != b"CD001":
            raise ValueError(f"Invalid ISO9660 Primary Volume Descriptor in: {umd_path}")

        volume_id = pvd[40:72].decode("latin1", errors="replace").strip()
        root_rec = pvd[156:190]
        root_lba = struct.unpack_from("<I", root_rec, 2)[0]
        root_len = struct.unpack_from("<I", root_rec, 10)[0]

        files: list[dict[str, Any]] = []
        queue: list[tuple[str, int, int]] = [("", root_lba, root_len)]
        visited: set[int] = set()

        while queue:
            prefix, lba, dlen = queue.pop(0)
            if lba in visited:
                continue
            visited.add(lba)
            for ent in _iter_iso_dir(umd, lba, dlen):
                rel = f"{prefix}/{ent['name']}" if prefix else ent["name"]
                if ent["is_dir"]:
                    queue.append((rel, ent["lba"], ent["size"]))
                else:
                    files.append({
                        "path": rel,
                        "lba": ent["lba"],
                        "size": ent["size"],
                    })

        by_upper = {f["path"].upper(): f for f in files}
        param_sfo: dict[str, Any] = {}
        if "PSP_GAME/PARAM.SFO" in by_upper:
            e = by_upper["PSP_GAME/PARAM.SFO"]
            param_sfo = parse_param_sfo(umd.read_at(e["lba"] * SECTOR_SIZE, e["size"]))

        executables: list[dict[str, Any]] = []
        for f in sorted(files, key=lambda x: x["path"].upper()):
            up = f["path"].upper()
            if (
                up in ("PSP_GAME/SYSDIR/EBOOT.BIN", "PSP_GAME/SYSDIR/BOOT.BIN")
                or up.endswith(".PRX")
            ):
                blob = umd.read_at(f["lba"] * SECTOR_SIZE, f["size"])
                info = classify_psp_binary(blob)
                info["path"] = f["path"]
                info["lba"] = f["lba"]
                info["sha256"] = hashlib.sha256(blob).hexdigest()
                executables.append(info)

        usrdir_files = [f for f in files if f["path"].upper().startswith("PSP_GAME/USRDIR/")]
        usrdir_bytes = sum(f["size"] for f in usrdir_files)

        return {
            "platform": "psp",
            "source_path": str(umd_path),
            "source_size_bytes": umd_path.stat().st_size,
            "source_head_4mb_sha256": sha_prefix.hexdigest(),
            "container": "CSO" if umd.is_cso else "ISO",
            "cso_version": umd.version if umd.is_cso else None,
            "uncompressed_iso_bytes": umd.total_bytes,
            "volume_id": volume_id,
            "param_sfo": param_sfo,
            "disc_id": param_sfo.get("DISC_ID", ""),
            "title": param_sfo.get("TITLE", ""),
            "disc_version": param_sfo.get("DISC_VERSION", ""),
            "psp_system_ver": param_sfo.get("PSP_SYSTEM_VER", ""),
            "total_file_count": len(files),
            "usrdir_file_count": len(usrdir_files),
            "usrdir_total_bytes": usrdir_bytes,
            "executables": executables,
        }


def build_elf_summary(report: dict[str, Any]) -> dict[str, Any]:
    eboot = next(
        (e for e in report["executables"] if e["path"].upper().endswith("SYSDIR/EBOOT.BIN")),
        report["executables"][0] if report["executables"] else None,
    )
    boot = next(
        (e for e in report["executables"] if e["path"].upper().endswith("SYSDIR/BOOT.BIN")),
        None,
    )
    primary = boot if (boot and not boot.get("encrypted") and boot.get("elf")) else eboot
    elf_info = primary.get("elf", {}) if primary else {}
    return {
        "platform": "psp",
        "elf": primary["path"] if primary else "",
        "disc_id": report.get("disc_id", ""),
        "title": report.get("title", ""),
        "container": report.get("container", ""),
        "encrypted": bool(primary.get("encrypted", False)) if primary else False,
        "format": primary.get("format", "") if primary else "",
        "code_bytes": elf_info.get("code_bytes", 0),
        "data_bytes": elf_info.get("data_bytes", 0),
        "symtab_func_count": elf_info.get("symtab_func_count", 0),
        "module_count": len(report["executables"]),
    }


def main() -> int:
    ap = argparse.ArgumentParser(description="Non-destructive PSP UMD (.cso/.iso) Inspector")
    ap.add_argument("image", type=Path, help="Path to PSP .cso or .iso image (read-only)")
    ap.add_argument("--out-decomp", type=Path, default=None, help="Emit docs/umd_inspect.json and docs/elf_summary.json here")
    ap.add_argument("--decompress-iso", type=Path, default=None, help="Expand a .cso image to a raw .iso without modifying the source")
    ap.add_argument("--json", action="store_true", help="Print full JSON report to stdout")
    args = ap.parse_args()

    if not args.image.is_file():
        print(f"[error] File not found: {args.image}", file=sys.stderr)
        return 1

    if args.decompress_iso is not None:
        with UmdReader(args.image) as umd:
            written = umd.decompress_to_iso(args.decompress_iso)
        print(f"[ok] Decompressed {args.image.name} -> {args.decompress_iso} ({written:,} bytes)")

    report = inspect_umd(args.image)
    elf_summary = build_elf_summary(report)

    if args.out_decomp is not None:
        docs_dir = args.out_decomp / "docs"
        docs_dir.mkdir(parents=True, exist_ok=True)
        (docs_dir / "umd_inspect.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
        (docs_dir / "elf_summary.json").write_text(json.dumps(elf_summary, indent=2), encoding="utf-8")

    if args.json:
        print(json.dumps(report, indent=2))
    else:
        print(f"Title:        {report['title'] or '(unknown)'}")
        print(f"Disc ID:      {report['disc_id'] or '(unknown)'}  (v{report['disc_version'] or '?'}, FW {report['psp_system_ver'] or '?'})")
        print(f"Container:    {report['container']} ({report['source_size_bytes']:,} bytes -> {report['uncompressed_iso_bytes']:,} bytes ISO)")
        print(f"Volume ID:    {report['volume_id']}")
        print(f"Files:        {report['total_file_count']} total, {report['usrdir_file_count']} in USRDIR ({report['usrdir_total_bytes']:,} bytes)")
        print(f"Executables:  {len(report['executables'])}")
        for exe in report["executables"]:
            enc = "encrypted ~PSP" if exe.get("encrypted") else exe["format"]
            mod = f" [{exe['module_name']}]" if exe.get("module_name") else ""
            print(f"  - {exe['path']} ({exe['size']:,} bytes, {enc}){mod}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
