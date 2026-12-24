#!/usr/bin/env python3
"""Canonical 32-Bit Guest RDRAM Layout Auditor & Generator (`guest_layout_gen.py`).

Prevents 64-bit host (`sizeof(void *) == 8`) vs. 32-bit console guest RDRAM
(`sizeof(ptr32) == 4`) struct layout corruption across N64, PS1, and PS2 ports.

Modes:
  --audit <decomp_dir> [--json-out <path>]
      Scans decomp headers for structs containing native C pointer members that
      would shift on x64 hosts, plus wave-duplicated structs (`*W11*`, `*Part01*`).

  --scaffold <out_header> --prefix <Prefix> --platform <ps2|n64|ps1> --game "<Title>"
      Emits a standalone C99 + C++20 verified `<prefix>_<platform>_layouts.h` header
      with explicit 32-bit guest pointer types, static assertions, and safe RDRAM
      memcpy accessors.
"""
from __future__ import annotations

import argparse
import json
from pathlib import Path
import re
import sys
from typing import Any

STRUCT_RE = re.compile(r"(?:typedef\s+)?struct\s+(\w*)\s*\{([^{}]*)\}\s*(\w*)\s*;", re.S)
FIELD_DECL_RE = re.compile(r"^\s*(?:const\s+|volatile\s+)*([A-Za-z_]\w*(?:\s*\*+)?)\s+([^;]+);", re.M)
FUNC_PTR_RE = re.compile(r"\(\s*\*\s*([A-Za-z_]\w*)\s*\)\s*\([^;]*\)")
WAVE_STRUCT_NAME_RE = re.compile(r"(?:W\d{1,3}(?:$|[A-Z_])|_w\d{1,3}(?:_|$)|Part\d{2,3}(?:$|[A-Z_]))")
ARRAY_RE = re.compile(r"^(.*?)\[(0x[0-9A-Fa-f]+|\d+)\]$")
COMMENTS_RE = re.compile(r"//[^\n]*|/\*.*?\*/", re.S)

RDRAM_MASKS = {
    "ps2": "0x01FFFFFFu",
    "n64": "0x007FFFFFu",
    "ps1": "0x001FFFFFu",
    "wiiu": "0x7FFFFFFFu",
}

PRIMITIVE_INFO: dict[str, tuple[int, int]] = {
    "u8": (1, 1), "s8": (1, 1), "uint8_t": (1, 1), "int8_t": (1, 1), "char": (1, 1), "bool": (1, 1), "_Bool": (1, 1),
    "u16": (2, 2), "s16": (2, 2), "uint16_t": (2, 2), "int16_t": (2, 2), "short": (2, 2),
    "u32": (4, 4), "s32": (4, 4), "uint32_t": (4, 4), "int32_t": (4, 4), "int": (4, 4), "f32": (4, 4), "float": (4, 4),
    "u64": (8, 8), "s64": (8, 8), "uint64_t": (8, 8), "int64_t": (8, 8), "f64": (8, 8), "double": (8, 8),
    "u128": (16, 16), "s128": (16, 16),
}


def _align_up(val: int, align: int) -> int:
    return (val + align - 1) & ~(align - 1)


def _strip_comments(text: str) -> str:
    return COMMENTS_RE.sub("", text)


def _estimate_field_layout(base_type: str, decl: str, is_x64: bool) -> tuple[bool, int, int]:
    """Return (is_pointer, size_bytes, align_bytes) for a C struct field declaration."""
    clean_decl = decl.split(":", 1)[0].strip()
    is_ptr = "*" in base_type or clean_decl.startswith("*") or bool(FUNC_PTR_RE.search(decl))
    count = 1
    m = ARRAY_RE.match(clean_decl.rstrip())
    if m:
        try:
            count = max(1, int(m.group(2), 0))
        except ValueError:
            count = 1

    if is_ptr:
        sz = 8 if is_x64 else 4
        return True, sz * count, sz

    bt = base_type.replace("*", "").strip().split()[-1] if base_type.strip() else "u32"
    sz, al = PRIMITIVE_INFO.get(bt, (4, 4))
    return False, sz * count, al


def audit_decomp_headers(decomp_dir: Path) -> dict[str, Any]:
    inc_dir = decomp_dir / "include"
    game_dir = decomp_dir / "src" / "game"
    if not inc_dir.is_dir() and not game_dir.is_dir():
        raise FileNotFoundError(f"Neither include/ nor src/game/ found in: {decomp_dir}")

    seen: set[Path] = set()
    headers: list[Path] = []
    for root in (inc_dir, game_dir):
        if root.is_dir():
            for p in sorted(root.rglob("*.h")):
                if p.name != "common.h" and not p.name.endswith("_layouts.h") and p not in seen:
                    seen.add(p)
                    headers.append(p)

    total_structs = 0
    ptr_structs = 0
    shifted_fields_total = 0
    wave_structs: list[dict[str, str]] = []
    affected: list[dict[str, Any]] = []

    for hp in headers:
        rel = hp.relative_to(decomp_dir).as_posix()
        raw = hp.read_text(encoding="utf-8", errors="replace")
        clean = _strip_comments(raw)

        for tag, body, td in STRUCT_RE.findall(clean):
            name = td or tag
            if not name:
                continue
            total_structs += 1
            if WAVE_STRUCT_NAME_RE.search(name):
                wave_structs.append({"file": rel, "struct": name})

            off32 = 0
            off64 = 0
            has_ptr = False
            shifted = 0
            for fm in FIELD_DECL_RE.finditer(body):
                btype = fm.group(1).strip()
                for part in fm.group(2).split(","):
                    part = part.strip()
                    if not part:
                        continue
                    is_ptr, sz32, al32 = _estimate_field_layout(btype, part, is_x64=False)
                    _, sz64, al64 = _estimate_field_layout(btype, part, is_x64=True)
                    off32 = _align_up(off32, al32)
                    off64 = _align_up(off64, al64)
                    if is_ptr:
                        has_ptr = True
                    elif off32 != off64:
                        shifted += 1
                    off32 += sz32
                    off64 += sz64

            if has_ptr:
                ptr_structs += 1
                shifted_fields_total += shifted
                if shifted > 0:
                    affected.append({
                        "file": rel,
                        "struct": name,
                        "shifted_fields": shifted,
                        "est_size_32": _align_up(off32, 4),
                        "est_size_64": _align_up(off64, 8),
                    })

    affected.sort(key=lambda r: (-r["shifted_fields"], r["file"], r["struct"]))
    return {
        "decomp_dir": str(decomp_dir),
        "headers_scanned": len(headers),
        "total_structs": total_structs,
        "structs_with_native_pointers": ptr_structs,
        "structs_with_x64_offset_shift": len(affected),
        "total_x64_shifted_fields": shifted_fields_total,
        "wave_duplicated_structs": len(wave_structs),
        "wave_structs_sample": wave_structs[:25],
        "top_shifted_structs": affected[:30],
    }


def render_layout_header(
    prefix: str,
    platform: str,
    game: str,
    elf_id: str | None,
) -> str:
    p_orig = prefix.strip()
    p_upper = re.sub(r"[^A-Za-z0-9]+", "_", p_orig).strip("_").upper() or "GAME"
    p_lower = p_upper.lower()
    p_pascal = "".join(w[:1].upper() + w[1:] for w in re.split(r"[^A-Za-z0-9]+", p_orig) if w) or "Game"
    plat = platform.lower()
    guard = f"{p_upper}_{plat.upper()}_LAYOUTS_H"
    mask_macro = f"{p_upper}_RDRAM_MASK"
    mask_val = RDRAM_MASKS[plat]
    ptr_type = f"{p_pascal}GuestPtr32"
    sa_macro = f"{p_upper}_STATIC_ASSERT"
    title_str = f"{game} ({elf_id})" if elf_id else game

    n64_note = ""
    if plat == "n64":
        n64_note = (
            " * Note on N64Recomp byte swizzle: N64Recomp RDRAM is byte-swapped per 32-bit\n"
            " * word (`addr ^ 3` for 8-bit, `addr ^ 2` for 16-bit). When reading N64Recomp RDRAM\n"
            " * buffers in PC port hooks/mods, use MEM_B/MEM_H/MEM_W or apply XOR-3/XOR-2.\n"
        )
    elif plat == "wiiu":
        n64_note = (
            " * Note on Wii U (PowerPC Espresso) endianness: Guest RAM is big-endian 32-bit.\n"
            " * On little-endian x64 hosts, byte-swap 16/32-bit values when reading or writing\n"
            " * raw guest memory buffers (or use the runtime's endian-aware MEM helpers).\n"
        )

    return f"""/*
 * Canonical 32-bit {plat.upper()} Guest RDRAM Offsets & Safe Accessors for {title_str}.
 *
 * IMPORTANT (64-bit Windows PC Port vs. 32-bit Guest RDRAM):
 * Golem's native Windows PC ports are 64-bit (x64) executables hosting a 32-bit
 * console RDRAM buffer (masked with {mask_val}). Because host `void *` is 8 bytes on x64
 * while console guest pointers are 4 bytes, NEVER cast `rdram + guest_addr` to a
 * decomp C struct containing native C pointer members (`T *` / `void *`) — every field
 * after the first pointer shifts by +4/+8+ bytes on x64 and corrupts memory.
 *
{n64_note} * Use explicit `{ptr_type}` (uint32_t) guest pointers, verified 32-bit byte-offset
 * constants, `_Static_assert` offset checks, and `{p_lower}_rdram_read_*`/`write_*`
 * helpers whenever reading or patching guest RDRAM from PC port hooks or mods.
 */
#ifndef {guard}
#define {guard}

#include <stddef.h>
#include <stdint.h>
#include <string.h>

#ifdef __cplusplus
extern "C" {{
#endif

typedef uint32_t {ptr_type};

#ifndef {mask_macro}
#define {mask_macro} {mask_val}
#endif

#if defined(__cplusplus)
#define {sa_macro}(cond, msg) static_assert(cond, msg)
#elif defined(__STDC_VERSION__) && __STDC_VERSION__ >= 201112L
#define {sa_macro}(cond, msg) _Static_assert(cond, msg)
#else
#define {p_upper}_SA_CAT_(a, b) a##b
#define {p_upper}_SA_CAT(a, b) {p_upper}_SA_CAT_(a, b)
#if defined(__GNUC__) || defined(__clang__)
#define {p_upper}_SA_UNUSED __attribute__((unused))
#else
#define {p_upper}_SA_UNUSED
#endif
#define {sa_macro}(cond, msg) typedef char {p_upper}_SA_CAT({p_lower}_sa_, __LINE__)[(cond) ? 1 : -1] {p_upper}_SA_UNUSED
#endif

{sa_macro}(sizeof({ptr_type}) == 4u, "{plat.upper()} guest pointers must remain 32-bit (4 bytes)");

/* Safe RDRAM byte-offset read/write helpers (endian-clean, unaligned-safe on x64) */
static inline uint8_t {p_lower}_rdram_read_u8(const uint8_t *rdram, {ptr_type} base, uint32_t off) {{
    return rdram[(base + off) & {mask_macro}];
}}

static inline int8_t {p_lower}_rdram_read_s8(const uint8_t *rdram, {ptr_type} base, uint32_t off) {{
    return (int8_t)rdram[(base + off) & {mask_macro}];
}}

static inline uint16_t {p_lower}_rdram_read_u16(const uint8_t *rdram, {ptr_type} base, uint32_t off) {{
    uint16_t v = 0u;
    memcpy(&v, rdram + ((base + off) & {mask_macro}), sizeof(v));
    return v;
}}

static inline int16_t {p_lower}_rdram_read_s16(const uint8_t *rdram, {ptr_type} base, uint32_t off) {{
    int16_t v = 0;
    memcpy(&v, rdram + ((base + off) & {mask_macro}), sizeof(v));
    return v;
}}

static inline uint32_t {p_lower}_rdram_read_u32(const uint8_t *rdram, {ptr_type} base, uint32_t off) {{
    uint32_t v = 0u;
    memcpy(&v, rdram + ((base + off) & {mask_macro}), sizeof(v));
    return v;
}}

static inline int32_t {p_lower}_rdram_read_s32(const uint8_t *rdram, {ptr_type} base, uint32_t off) {{
    int32_t v = 0;
    memcpy(&v, rdram + ((base + off) & {mask_macro}), sizeof(v));
    return v;
}}

static inline float {p_lower}_rdram_read_f32(const uint8_t *rdram, {ptr_type} base, uint32_t off) {{
    float v = 0.0f;
    memcpy(&v, rdram + ((base + off) & {mask_macro}), sizeof(v));
    return v;
}}

static inline {ptr_type} {p_lower}_rdram_read_ptr32(const uint8_t *rdram, {ptr_type} base, uint32_t off) {{
    return ({ptr_type}){p_lower}_rdram_read_u32(rdram, base, off);
}}

static inline void {p_lower}_rdram_write_u8(uint8_t *rdram, {ptr_type} base, uint32_t off, uint8_t v) {{
    rdram[(base + off) & {mask_macro}] = v;
}}

static inline void {p_lower}_rdram_write_u16(uint8_t *rdram, {ptr_type} base, uint32_t off, uint16_t v) {{
    memcpy(rdram + ((base + off) & {mask_macro}), &v, sizeof(v));
}}

static inline void {p_lower}_rdram_write_u32(uint8_t *rdram, {ptr_type} base, uint32_t off, uint32_t v) {{
    memcpy(rdram + ((base + off) & {mask_macro}), &v, sizeof(v));
}}

static inline void {p_lower}_rdram_write_s32(uint8_t *rdram, {ptr_type} base, uint32_t off, int32_t v) {{
    memcpy(rdram + ((base + off) & {mask_macro}), &v, sizeof(v));
}}

static inline void {p_lower}_rdram_write_f32(uint8_t *rdram, {ptr_type} base, uint32_t off, float v) {{
    memcpy(rdram + ((base + off) & {mask_macro}), &v, sizeof(v));
}}

static inline void {p_lower}_rdram_write_ptr32(uint8_t *rdram, {ptr_type} base, uint32_t off, {ptr_type} v) {{
    {p_lower}_rdram_write_u32(rdram, base, off, (uint32_t)v);
}}

/*
 * Define verified 32-bit guest struct layouts and offset assertions below.
 * Example (keep every pointer field typed as {ptr_type}, never T*):
 *
 *   typedef struct {p_pascal}GuestActorSample {{
 *       {ptr_type} vtable_ptr;   // +0x00
 *       uint32_t   flags;        // +0x04
 *       float      pos[3];       // +0x08
 *   }} {p_pascal}GuestActorSample;
 *   {sa_macro}(offsetof({p_pascal}GuestActorSample, flags) == 0x04u, "flags offset");
 *   {sa_macro}(sizeof({p_pascal}GuestActorSample) == 0x14u, "GuestActorSample size");
 */

#ifdef __cplusplus
}}
#endif

#endif /* {guard} */
"""


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--audit", type=Path, help="Path to semantic/<Game>/decomp to audit headers")
    ap.add_argument("--json-out", type=Path, help="Optional JSON output path for --audit")
    ap.add_argument("--scaffold", type=Path, help="Output path to write a starter *_layouts.h header")
    ap.add_argument("--prefix", default="Game", help="Symbol prefix for --scaffold (e.g., Enb, Eg, Er)")
    ap.add_argument("--platform", choices=("ps2", "n64", "ps1", "wiiu"), default="ps2", help="Console platform")
    ap.add_argument("--game", default="Game", help="Game title for header banner")
    ap.add_argument("--elf", default=None, help="Optional ELF/ROM ID for header banner")
    args = ap.parse_args()

    if args.audit:
        report = audit_decomp_headers(args.audit.resolve())
        if args.json_out:
            args.json_out.parent.mkdir(parents=True, exist_ok=True)
            args.json_out.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
        print(
            f"[guest_layout_gen] scanned={report['headers_scanned']} headers | "
            f"structs={report['total_structs']} | ptr_structs={report['structs_with_native_pointers']} | "
            f"x64_shifted_structs={report['structs_with_x64_offset_shift']} ({report['total_x64_shifted_fields']} fields) | "
            f"wave_structs={report['wave_duplicated_structs']}"
        )
        for row in report["top_shifted_structs"][:10]:
            print(
                f"  - {row['struct']} ({row['file']}): "
                f"{row['shifted_fields']} shifted fields (32b={row['est_size_32']}B vs 64b={row['est_size_64']}B)"
            )
        return 0

    if args.scaffold:
        content = render_layout_header(args.prefix, args.platform, args.game, args.elf)
        args.scaffold.parent.mkdir(parents=True, exist_ok=True)
        args.scaffold.write_text(content, encoding="utf-8")
        print(f"[guest_layout_gen] wrote canonical 32-bit guest layout header: {args.scaffold}")
        return 0

    ap.error("Specify either --audit <decomp_dir> or --scaffold <out_header>.")
    return 2


if __name__ == "__main__":
    raise SystemExit(main())
