#!/usr/bin/env python3
"""Turnkey PS2 CHD/ISO matching-decomp bootstrapper powered by shared_library + decomp_tools."""
from __future__ import annotations

import argparse
import contextlib
import hashlib
import io
import json
import os
from pathlib import Path
import re
import struct
import subprocess
import sys
import tempfile

SCRIPT_DIR = Path(__file__).resolve().parent
GOLEM_ROOT = Path(__file__).resolve().parents[4]
PS2_HUB = GOLEM_ROOT
DECOMP_ROOT = GOLEM_ROOT
CHD_PEEK = GOLEM_ROOT / "toolchain" / "bundled" / "ps2-chd" / "build" / "chd_iso_peek.exe"
SHARED_LIB_DIR = Path(os.environ.get("GOLEM_VAULT_DIR", str(GOLEM_ROOT / "vault"))) / "ps2"
WIN_TAR = Path(os.environ.get("SystemRoot", r"C:\Windows")) / "System32" / "tar.exe"


def clean_title(path: Path) -> str:
    stem = re.sub(r"\s*[\(\[][^\)\]]*[\)\]]", "", path.stem).strip()
    return stem or path.stem


def make_slug(title: str) -> str:
    words = re.findall(r"[A-Za-z0-9]+", title.lower())
    return "_".join(words[:4]) if words else "ps2game"


def parse_system_cnf(text: str) -> dict[str, str]:
    out: dict[str, str] = {}
    for raw in text.splitlines():
        if "=" in raw:
            k, v = raw.split("=", 1)
            out[k.strip().upper()] = v.strip()
    return out


def normalize_cdrom_path(boot2: str) -> str:
    s = re.sub(r"^cdrom\d*:", "", boot2.strip(), flags=re.IGNORECASE)
    s = s.replace("\\", "/").lstrip("/")
    return s.split(";", 1)[0]


def inspect_disc_chd(chd_path: Path, tmp_dir: Path) -> tuple[dict, Path, list[str]]:
    out = subprocess.check_output([str(CHD_PEEK), str(chd_path), "list"], text=True, errors="replace")
    files: list[tuple[str, int, int]] = []
    for ln in out.splitlines():
        if "\t" in ln:
            p, l, s = ln.split("\t", 2)
            files.append((p, int(l), int(s)))

    fmap = {p.lower(): (p, lba, sz) for p, lba, sz in files}
    if "system.cnf" not in fmap:
        raise RuntimeError("SYSTEM.CNF not found in CHD")
    _, clba, csz = fmap["system.cnf"]
    cnf_file = tmp_dir / "SYSTEM.CNF"
    subprocess.check_call([str(CHD_PEEK), str(chd_path), "extract", str(clba), str(csz), str(cnf_file)])
    cnf = parse_system_cnf(cnf_file.read_text(encoding="latin-1", errors="replace"))

    boot_rel = normalize_cdrom_path(cnf.get("BOOT2", ""))
    key = boot_rel.lower()
    if key not in fmap:
        bn = Path(boot_rel).name.lower()
        matches = [v for k, v in fmap.items() if Path(k).name == bn]
        if not matches:
            raise RuntimeError(f"BOOT2 '{boot_rel}' not found in CHD")
        orig_p, elba, esz = matches[0]
    else:
        orig_p, elba, esz = fmap[key]

    elf_path = tmp_dir / Path(orig_p).name
    subprocess.check_call([str(CHD_PEEK), str(chd_path), "extract", str(elba), str(esz), str(elf_path)])
    disc_files = [p for p, _, _ in files]
    return cnf, elf_path, disc_files


def inspect_disc_iso(iso_path: Path, tmp_dir: Path) -> tuple[dict, Path, list[str]]:
    proc = subprocess.check_output([str(WIN_TAR), "-tf", str(iso_path)], text=True, errors="replace")
    entries = [ln.strip().replace("\\", "/") for ln in proc.splitlines() if ln.strip() and ln.strip() != "."]
    emap = {e.lower(): e for e in entries}
    if "system.cnf" not in emap:
        raise RuntimeError("SYSTEM.CNF not found in ISO")
    subprocess.check_call([str(WIN_TAR), "-xf", str(iso_path), "-C", str(tmp_dir), emap["system.cnf"]])
    cnf_file = tmp_dir / emap["system.cnf"]
    cnf = parse_system_cnf(cnf_file.read_text(encoding="latin-1", errors="replace"))
    boot_rel = normalize_cdrom_path(cnf.get("BOOT2", ""))
    bkey = boot_rel.lower()
    target_entry = emap.get(bkey) or next((v for k, v in emap.items() if Path(k).name == Path(boot_rel).name.lower()), None)
    if not target_entry:
        raise RuntimeError(f"BOOT2 '{boot_rel}' not found in ISO")
    subprocess.check_call([str(WIN_TAR), "-xf", str(iso_path), "-C", str(tmp_dir), target_entry])
    return cnf, tmp_dir / target_entry, entries


def analyze_elf_layout(elf_path: Path) -> dict:
    data = elf_path.read_bytes()
    if len(data) < 52 or data[:4] != b"\x7fELF":
        raise ValueError(f"Invalid ELF: {elf_path}")
    _, _, _, _, e_entry, e_phoff, e_shoff, _, _, e_phent, e_phnum, e_shent, e_shnum, e_shstr = struct.unpack_from("<16sHHIIIIIHHHHHH", data, 0)

    gp_val = 0
    vram_start = 0x00100000
    file_size = len(data)
    bss_size = 0
    rom_bytes = b""
    symtab_funcs: list[tuple[int, str]] = []
    compiler = "stripped/unknown"

    # Extract PT_LOAD for rom_bytes & bss_size
    pt_loads = []
    for i in range(e_phnum):
        p_type, p_off, p_vaddr, _, p_filesz, p_memsz, p_flags, _ = struct.unpack_from("<IIIIIIII", data, e_phoff + i * e_phent)
        if p_type == 1 and p_filesz > 0:
            pt_loads.append((p_off, p_vaddr, p_filesz, p_memsz, p_flags))
    if pt_loads:
        vram_start = pt_loads[0][1]
        rom_bytes = b"".join(data[o : o + fs] for o, _, fs, _, _ in pt_loads)
        last = pt_loads[-1]
        bss_size = max(0, last[3] - last[2])

    if e_shoff and e_shnum and e_shstr < e_shnum:
        shdrs = [struct.unpack_from("<IIIIIIIIII", data, e_shoff + i * e_shent) for i in range(e_shnum)]
        st_off, st_sz = shdrs[e_shstr][4], shdrs[e_shstr][5]
        shstrtab = data[st_off : st_off + st_sz]

        def sh_name(idx: int) -> str:
            end = shstrtab.find(b"\x00", idx)
            return shstrtab[idx:end].decode("latin-1", errors="replace") if idx < len(shstrtab) else ""

        sdata_vaddr = 0
        for f in shdrs:
            nm = sh_name(f[0])
            if nm == ".reginfo" and f[5] >= 24:
                gp_val = struct.unpack_from("<I", data, f[4] + 20)[0]
            elif nm == ".sdata":
                sdata_vaddr = f[3]
            elif nm == ".comment" and f[5] > 0:
                strs = [m.decode("latin-1", errors="replace").strip() for m in re.findall(rb"[\x20-\x7e]{4,64}", data[f[4] : f[4] + f[5]])]
                if strs:
                    compiler = strs[0]
            elif f[1] == 2 and f[9] >= 16:  # SHT_SYMTAB
                str_hdr = shdrs[f[6]]
                strtab = data[str_hdr[4] : str_hdr[4] + str_hdr[5]]
                for j in range(f[5] // f[9]):
                    sn, sv, _, sinfo = struct.unpack_from("<IIIB", data, f[4] + j * f[9])
                    if (sinfo & 0x0F) == 2 and sv != 0 and sn < len(strtab):
                        end = strtab.find(b"\x00", sn)
                        sym = strtab[sn:end].decode("latin-1", errors="replace")
                        if sym:
                            symtab_funcs.append((sv, sym))
        if gp_val == 0 and sdata_vaddr:
            gp_val = sdata_vaddr + 0x7FF0

    return {
        "entry": e_entry,
        "gp": gp_val,
        "vram_start": vram_start,
        "rom_size": len(rom_bytes),
        "rom_sha1": hashlib.sha1(rom_bytes).hexdigest() if rom_bytes else "",
        "elf_sha1": hashlib.sha1(data).hexdigest(),
        "bss_size": bss_size,
        "compiler": compiler,
        "symtab_funcs": sorted(set(symtab_funcs)),
        "rom_bytes": rom_bytes,
    }


def collect_seeded_symbols(elf_path: Path, symtab_funcs: list[tuple[int, str]]) -> tuple[dict[int, tuple[str, str]], dict]:
    if str(SCRIPT_DIR) not in sys.path:
        sys.path.insert(0, str(SCRIPT_DIR))
    import ps2_shared_lib  # type: ignore

    with contextlib.redirect_stdout(io.StringIO()):
        rep = ps2_shared_lib.cmd_scan(argparse.Namespace(elf=str(elf_path), out=None, json=True))

    # va -> (name, source_tag)
    syms: dict[int, tuple[str, str]] = {}
    for va, name in symtab_funcs:
        syms[va] = (name, "unstripped_symtab")

    hits = rep.get("hits", {})
    layer_order = [
        ("klib_syscalls", "klib"),
        ("sdk_1.6_unique", "sdk_1.6"),
        ("sdk_2.2_unique", "sdk_2.2"),
        ("sdk_ico_unique", "sdk_ico"),
        ("fromsoftware_ps2_unique", "fromsoftware_ps2"),
    ]
    for key, tag in layer_order:
        for h in hits.get(key, []):
            va = h["addr"]
            syms.setdefault(va, (h["name"], tag))

    return syms, rep


def format_symbol_addrs(title: str, elf_name: str, syms: dict[int, tuple[str, str]]) -> str:
    lines = [
        f"// Pre-seeded symbols for {title} ({elf_name})",
        "// Generated cleanly by ps2_decomp_bootstrap.py (klib + shared_library + symtab).",
        "",
    ]
    for va in sorted(syms.keys()):
        name, src = syms[va]
        safe = re.sub(r"[^A-Za-z0-9_.$]", "_", name)
        lines.append(f"{safe} = 0x{va:08X}; // type:func ({src})")
    return "\n".join(lines) + "\n"


def format_splat_yaml(title: str, slug: str, elf_name: str, layout: dict) -> str:
    compiler = "MWCC" if "MW " in layout["compiler"] or "CodeWarrior" in layout["compiler"] else "EEGCC"
    return f"""# splat starter configuration: {title} ({elf_name})
name: {slug}
sha1: {layout['rom_sha1']}
options:
  basename: {slug}
  target_path: baserom/{slug}.rom
  elf_path: build/{slug}.elf
  base_path: ..
  platform: ps2
  compiler: {compiler}

  gp_value: 0x{layout['gp']:08X}
  ld_gp_expression: "0x{layout['gp']:08X}"

  asm_path: asm
  src_path: src
  build_path: build
  ld_script_path: build/splat.ld

  symbol_addrs_path:
    - config/symbol_addrs.txt
  undefined_funcs_auto_path: config/undefined_funcs_auto.txt
  undefined_syms_auto_path: config/undefined_syms_auto.txt

  find_file_boundaries: False
  disassemble_all: True
  disasm_unknown: True
  create_c_files: False
  use_gp_rel_macro_nonmatching: True
  string_encoding: ASCII
  data_string_encoding: ASCII
  mips_abi_gpr: numeric
  mips_abi_float_regs: numeric

segments:
  - name: main
    type: code
    start: 0x000000
    vram: 0x{layout['vram_start']:08X}
    bss_size: 0x{layout['bss_size']:X}
    subsegments:
      - [0x000000, asm]
  - [0x{layout['rom_size']:X}]
"""


def format_diff_settings(slug: str, elf_name: str) -> str:
    return f'''def apply(config, args):
    config["arch"] = "mipsee"
    config["baseimg"] = "baserom/{slug}.rom"
    config["myimg"] = "build/{slug}.elf"
    config["mapfile"] = "build/{slug}.map"
    config["source_directories"] = ["src", "include"]
    config["objdump_executable"] = "mips-linux-gnu-objdump"
    config["show_line_numbers_default"] = True
'''


def format_decomp_tools_bridge(slug: str, mode: str = "semantic") -> str:
    if mode == "matching":
        return f'''#!/usr/bin/env python3
"""Project bridge to shared R:\\Decompilation\\utilities\\decomp_tools\\ (legacy matching mode)."""
from __future__ import annotations

import argparse
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parent.parent


def find_decomp_tools() -> Path:
    for base in (ROOT, *ROOT.parents):
        cand = base / "utilities" / "decomp_tools"
        if (cand / "m2c").is_dir():
            return cand
    for cand in (Path("R:/Decompilation/utilities/decomp_tools"),):
        if cand.is_dir():
            return cand
    raise FileNotFoundError("Cannot locate Decompilation/utilities/decomp_tools")


def main() -> int:
    parser = argparse.ArgumentParser(description="{slug} bridge for shared decomp_tools.")
    sub = parser.add_subparsers(dest="cmd", required=True)
    for name in ("m2c", "ctx", "fnpack", "namepack", "fields", "asmdiff", "verify"):
        sub.add_parser(name)
    args, rest = parser.parse_known_args()
    tools = find_decomp_tools() / "scripts"
    mapping = {{
        "m2c": [str(tools / "m2c_run.py"), "--repo", str(ROOT)],
        "ctx": [str(tools / "m2ctx_gen.py"), "--repo", str(ROOT)],
        "fnpack": [str(tools / "fnpack.py"), "--repo", str(ROOT)],
        "namepack": [str(tools / "namepack.py"), "rank", "--repo", str(ROOT)],
        "fields": [str(tools / "namepack.py"), "fields", "--repo", str(ROOT)],
        "asmdiff": [str(tools / "diff_run.py"), "asmdiff", "--repo", str(ROOT), "--algorithm", "difflib"],
        "verify": [str(tools / "semantic_verify.py"), "--repo", str(ROOT), "--platform", "ps2"],
    }}
    return subprocess.call([sys.executable, *mapping[args.cmd], *rest], cwd=ROOT)


if __name__ == "__main__":
    raise SystemExit(main())
'''
    return f'''#!/usr/bin/env python3
"""Project bridge to shared R:\\Decompilation\\utilities\\decomp_tools\\ (PS2 Semantic-Only)."""
from __future__ import annotations

import argparse
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parent.parent


def find_decomp_tools() -> Path:
    for base in (ROOT, *ROOT.parents):
        cand = base / "utilities" / "decomp_tools"
        if (cand / "m2c").is_dir():
            return cand
    for cand in (Path("R:/Decompilation/utilities/decomp_tools"),):
        if cand.is_dir():
            return cand
    raise FileNotFoundError("Cannot locate Decompilation/utilities/decomp_tools")


def main() -> int:
    parser = argparse.ArgumentParser(description="{slug} semantic bridge for shared decomp_tools.")
    sub = parser.add_subparsers(dest="cmd", required=True)
    for name in ("m2c", "ctx", "fnpack", "namepack", "fields", "verify", "bridge"):
        sub.add_parser(name)
    args, rest = parser.parse_known_args()
    tools = find_decomp_tools() / "scripts"
    mapping = {{
        "m2c": [str(tools / "m2c_run.py"), "--repo", str(ROOT)],
        "ctx": [str(tools / "m2ctx_gen.py"), "--repo", str(ROOT)],
        "fnpack": [str(tools / "fnpack.py"), "--repo", str(ROOT)],
        "namepack": [str(tools / "namepack.py"), "rank", "--repo", str(ROOT)],
        "fields": [str(tools / "namepack.py"), "fields", "--repo", str(ROOT)],
        "verify": [str(tools / "semantic_verify.py"), "--repo", str(ROOT), "--platform", "ps2"],
        "bridge": [str(tools / "semantic_bridge_gen.py"), "--platform", "ps2", "--manifest", str(ROOT / "config" / "semantic_overrides.json"), "--out-dir", str(ROOT / "bridge")],
    }}
    return subprocess.call([sys.executable, *mapping[args.cmd], *rest], cwd=ROOT)


if __name__ == "__main__":
    raise SystemExit(main())
'''


COMMON_H_PS2 = """#ifndef COMMON_H
#define COMMON_H

#include <stdint.h>
#include <stddef.h>

typedef uint8_t  u8;
typedef int8_t   s8;
typedef uint16_t u16;
typedef int16_t  s16;
typedef uint32_t u32;
typedef int32_t  s32;
typedef uint64_t u64;
typedef int64_t  s64;
typedef float    f32;
typedef double   f64;

#ifndef TRUE
#define TRUE 1
#endif
#ifndef FALSE
#define FALSE 0
#endif
#ifndef ABS
#define ABS(x) ((x) < 0 ? -(x) : (x))
#endif

#endif /* COMMON_H */
"""


def main() -> int:
    parser = argparse.ArgumentParser(description="Bootstrap a PS2 semantic decomp workspace from a .chd or .iso.")
    parser.add_argument("disc", help="Path to retail .chd or .iso")
    parser.add_argument("--out-dir", help="Output decomp workspace directory")
    parser.add_argument("--name", help="Display title override")
    parser.add_argument("--slug", help="Short project slug override")
    parser.add_argument("--mode", choices=("semantic", "matching"), default="semantic", help="Decomp mode (default: semantic)")
    parser.add_argument("--dry-run", action="store_true", help="Inspect and preview without writing files")

    args = parser.parse_args()
    disc = Path(args.disc).resolve()
    if not disc.is_file():
        print(f"[bootstrap] Disc not found: {disc}", file=sys.stderr)
        return 2

    title = args.name or clean_title(disc)
    slug = args.slug or make_slug(title)

    with tempfile.TemporaryDirectory() as td:
        tmp = Path(td)
        if disc.suffix.lower() == ".chd":
            cnf, elf_path, disc_files = inspect_disc_chd(disc, tmp)
        else:
            cnf, elf_path, disc_files = inspect_disc_iso(disc, tmp)

        layout = analyze_elf_layout(elf_path)
        syms, rep = collect_seeded_symbols(elf_path, layout["symtab_funcs"])
        ioprps = sorted({Path(p).name for p in disc_files if re.search(r"ioprp\d+", p, re.IGNORECASE)})

        sym_txt = format_symbol_addrs(title, elf_path.name, syms)
        yaml_txt = format_splat_yaml(title, slug, elf_path.name, layout)
        bridge_txt = format_decomp_tools_bridge(slug, args.mode)

        counts = rep.get("counts", {})
        mw = list(rep.get("middleware_by_family", {}).keys())

        if args.dry_run:
            print(f"=== DRY RUN ({args.mode}): {title} ({elf_path.name}) ===")
            print(f"Slug       : {slug}")
            print(f"VER/VMODE  : {cnf.get('VER', '?')} / {cnf.get('VMODE', '?')}")
            print(f"IOPRP      : {', '.join(ioprps) if ioprps else 'none on disc'}")
            print(f"Compiler   : {layout['compiler']}")
            print(f"Entry/GP   : 0x{layout['entry']:08X} / 0x{layout['gp']:08X}")
            print(f"ROM bytes  : {layout['rom_size']:,} B (sha1 {layout['rom_sha1'][:12]}...)")
            print(f"Pre-seeded : {len(syms)} unique function VAs (symtab={len(layout['symtab_funcs'])}, klib={counts.get('klib_syscalls',0)}, sdk22={counts.get('sdk_2.2_unique',0)}, sdk_ico={counts.get('sdk_ico_unique',0)}, fromsoft={counts.get('fromsoftware_ps2_unique',0)})")
            print(f"Middleware : {', '.join(mw) if mw else 'none detected in .rodata'}")
            print("--- Preview symbol_addrs.txt (first 15 lines) ---")
            for ln in sym_txt.splitlines()[:15]:
                print(" ", ln)
            return 0

        out_dir = Path(args.out_dir).resolve() if args.out_dir else (PS2_HUB / "games" / title / f"{slug}-decomp")
        (out_dir / "baserom").mkdir(parents=True, exist_ok=True)
        (out_dir / "config").mkdir(parents=True, exist_ok=True)
        (out_dir / "tools").mkdir(parents=True, exist_ok=True)
        (out_dir / "docs" / "progress").mkdir(parents=True, exist_ok=True)
        (out_dir / "src" / "game").mkdir(parents=True, exist_ok=True)
        (out_dir / "src" / "sce").mkdir(parents=True, exist_ok=True)
        (out_dir / "include").mkdir(parents=True, exist_ok=True)
        (out_dir / "bridge").mkdir(parents=True, exist_ok=True)

        (out_dir / "baserom" / elf_path.name).write_bytes(elf_path.read_bytes())
        (out_dir / "baserom" / f"{slug}.rom").write_bytes(layout["rom_bytes"])
        (out_dir / "config" / "symbol_addrs.txt").write_text(sym_txt, encoding="utf-8")
        (out_dir / "config" / f"{slug}.us.yaml").write_text(yaml_txt, encoding="utf-8")
        (out_dir / "tools" / "decomp_tools.py").write_text(bridge_txt, encoding="utf-8")

        if args.mode == "matching":
            diff_txt = format_diff_settings(slug, elf_path.name)
            (out_dir / "diff_settings.py").write_text(diff_txt, encoding="utf-8")
        else:
            (out_dir / "config" / "decomp_mode.json").write_text(
                json.dumps(
                    {
                        "mode": "semantic",
                        "platform": "ps2",
                        "game": title,
                        "binary_id": elf_path.name,
                        "verify_label": "Semantic C99 + Oracle",
                        "compiler": "clang -std=gnu99",
                        "sdk_policy": "quarantined",
                        "oracle_repo": "../recomp",
                    },
                    indent=2,
                ) + "\n",
                encoding="utf-8",
            )
            ov_path = out_dir / "config" / "semantic_overrides.json"
            if not ov_path.exists():
                ov_path.write_text(
                    json.dumps(
                        {"platform": "ps2", "headers": ["../include/common.h"], "float_epsilon": 0.0001, "functions": []},
                        indent=2,
                    ) + "\n",
                    encoding="utf-8",
                )
            common_h = out_dir / "include" / "common.h"
            if not common_h.exists():
                common_h.write_text(COMMON_H_PS2, encoding="utf-8")

        elf_sum = {
            "elf_name": elf_path.name,
            "size_bytes": len(layout["rom_bytes"]),
            "entry_point": f"0x{layout['entry']:08X}",
            "gp_value": f"0x{layout['gp']:08X}",
            "estimated_mips_stack_prologues": max(len(syms), layout["rom_size"] // 280),
        }
        (out_dir / "docs" / "elf_summary.json").write_text(json.dumps(elf_sum, indent=2) + "\n", encoding="utf-8")

        report_md = "\n".join([
            f"# Bootstrap Report — {title} (`{elf_path.name}`)",
            "",
            f"- **Mode:** `{args.mode}`",
            f"- **Boot ELF:** `baserom/{elf_path.name}` (`0x{layout['entry']:08X}`, `_gp=0x{layout['gp']:08X}`)",
            f"- **ROM bytes (`PT_LOAD`):** `baserom/{slug}.rom` (`{layout['rom_size']:,}` B, SHA-1 `{layout['rom_sha1']}`)",
            f"- **IOPRP:** {', '.join(ioprps) if ioprps else 'unknown'}",
            f"- **Target Compiler:** {layout['compiler']}",
            f"- **Pre-seeded symbols:** `{len(syms)}` (`symtab={len(layout['symtab_funcs'])}`, `klib={counts.get('klib_syscalls',0)}`, `sdk22={counts.get('sdk_2.2_unique',0)}`, `sdk_ico={counts.get('sdk_ico_unique',0)}`, `fromsoft={counts.get('fromsoftware_ps2_unique',0)}`)",
            f"- **Middleware:** {', '.join(mw) if mw else 'none'}",
            "",
            "## Next Steps",
            f"1. Split with `splat split config/{slug}.us.yaml` (when lifting ASM).",
            "2. Run `python tools/decomp_tools.py namepack --top 25` to rank highest-signal unnamed functions.",
            "3. Run `python tools/decomp_tools.py fields --all-globals --top 20` to inspect multi-field structs.",
            "4. Run `python tools/decomp_tools.py fnpack <func> --with-m2c` to draft C99 in `src/game/`.",
            "5. Run `python tools/decomp_tools.py verify --observer` to lint, Clang-check, and update Decomp Observer.",
            "",
        ])
        (out_dir / "docs" / "BOOTSTRAP_REPORT.md").write_text(report_md, encoding="utf-8")

        sem_verify = DECOMP_ROOT / "utilities" / "decomp_tools" / "scripts" / "semantic_verify.py"
        if args.mode == "semantic" and sem_verify.is_file():
            subprocess.call(
                [sys.executable, str(sem_verify), "--repo", str(out_dir), "--platform", "ps2", "--init-catalog"],
                cwd=out_dir,
            )

        print(f"[bootstrap] Created {out_dir} ({args.mode}) with {len(syms)} pre-seeded symbols")
        return 0


if __name__ == "__main__":
    raise SystemExit(main())
