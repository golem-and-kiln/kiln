#!/usr/bin/env python3
"""PowerPC Espresso Function Lifting Pack & DT_HOOK Generator (`ppc_fnpack.py`).

Extracts matching functions from `config/symbol_addrs.txt` alongside their
untouched `sub_XXXXXXXX` oracle C++ bodies from `recomp/src/ppc_recomp.*.cpp`,
resolves callees to demangled C++ names, lists `r3 + 0xOFF` (`this`) field
offsets accessed, and emits ready-to-paste `DT_HOOK(...)` stubs.
"""
from __future__ import annotations

import argparse
import re
from pathlib import Path
from typing import Any

SYM_RE = re.compile(r"^([A-Za-z_]\w*)\s*=\s*(0x[0-9A-Fa-f]+)\s*;(.*)$")
SIZE_RE = re.compile(r"\bsize:(0x[0-9A-Fa-f]+|\d+)", re.I)
DEM_RE = re.compile(r"\bdem:(.*)$")
SUB_DEF_RE = re.compile(r"\bPPC_FUNC_IMPL\s*\(\s*__imp__sub_([0-9A-Fa-f]{8})\s*\)|\bsub_([0-9A-Fa-f]{8})\s*\(")
CALL_RE = re.compile(r"\b(sub_[0-9A-Fa-f]{8}|imp_[A-Za-z0-9_]+)\s*\(")
THIS_OFF_RE = re.compile(r"r3\.u32\s*\+\s*(0x[0-9A-Fa-f]+|\d+)")


def load_symbols(sym_path: Path) -> tuple[list[dict[str, Any]], dict[int, dict[str, Any]]]:
    rows: list[dict[str, Any]] = []
    by_addr: dict[int, dict[str, Any]] = {}
    for line in sym_path.read_text(encoding="utf-8", errors="replace").splitlines():
        m = SYM_RE.match(line)
        if not m:
            continue
        name, addr_str, rest = m.group(1), m.group(2), m.group(3)
        if "type:func" not in rest.lower():
            continue
        addr = int(addr_str, 16)
        sm = SIZE_RE.search(rest)
        sz = int(sm.group(1), 0) if sm else 0
        dm = DEM_RE.search(rest)
        dem = dm.group(1).strip() if dm else name
        row = {"name": name, "addr": addr, "addr_hex": f"0x{addr:08X}", "size": sz, "dem": dem}
        rows.append(row)
        by_addr[addr] = row
    return rows, by_addr


def extract_oracle_bodies(recomp_src: Path, target_addrs: set[int]) -> dict[int, tuple[str, str]]:
    """Return {addr: (filename, body_text)} for matching `sub_XXXXXXXX` definitions."""
    wanted = {f"{a:08X}" for a in target_addrs}
    found: dict[int, tuple[str, str]] = {}
    if not wanted or not recomp_src.is_dir():
        return found

    for cpp in sorted(recomp_src.glob("ppc_recomp.*.cpp")):
        text = cpp.read_text(encoding="utf-8", errors="replace")
        # Quick substring filter before regex scanning
        hit_hex = [h for h in wanted if f"sub_{h}" in text or f"sub_{h.lower()}" in text]
        if not hit_hex:
            continue
        lines = text.splitlines()
        i = 0
        while i < len(lines) and len(found) < len(target_addrs):
            ln = lines[i]
            matched_addr: int | None = None
            for h in hit_hex:
                h_lo = h.lower()
                if (
                    f"PPC_FUNC(sub_{h})" in ln
                    or f"PPC_FUNC(sub_{h_lo})" in ln
                    or ((f"sub_{h}(" in ln or f"sub_{h_lo}(" in ln) and ("void " in ln or "PPC_FUNC" in ln))
                ) and "{" in "".join(lines[i : i + 2]):
                    matched_addr = int(h, 16)
                    break
            if matched_addr is None or matched_addr in found:
                i += 1
                continue
            start = i
            depth = 0
            started = False
            while i < len(lines):
                depth += lines[i].count("{") - lines[i].count("}")
                if lines[i].count("{") > 0:
                    started = True
                i += 1
                if started and depth <= 0:
                    break
            found[matched_addr] = (cpp.name, "\n".join(lines[start:i]))
    return found


def build_pack_markdown(
    selected: list[dict[str, Any]],
    by_addr: dict[int, dict[str, Any]],
    bodies: dict[int, tuple[str, str]],
) -> str:
    md = [
        "# PowerPC Espresso Function Lifting Pack",
        "",
        f"Functions included: **{len(selected)}**",
        "",
        "## `DT_HOOK` Stubs (for live shadow verification inside `dt-port`)",
        "",
        "```cpp",
    ]
    for fn in selected:
        safe = re.sub(r"[^A-Za-z0-9_]", "_", fn["name"])
        md.append(f'DT_HOOK({fn["addr_hex"]}, hook_{safe}, "{fn["dem"][:90]}");')
    md += ["```", ""]

    for fn in selected:
        md.append(f"## `{fn['addr_hex']}` — `{fn['dem']}` (`{fn['size']}` B)")
        md.append("")
        if fn["addr"] not in bodies:
            md.append("_Oracle body not found in `recomp/src/ppc_recomp.*.cpp`._")
            md.append("")
            continue
        fname, body = bodies[fn["addr"]]
        callees = sorted(set(CALL_RE.findall(body)))
        resolved: list[str] = []
        for c in callees:
            if c.startswith("sub_"):
                caddr = int(c[4:], 16)
                if caddr == fn["addr"]:
                    continue
                if caddr in by_addr:
                    resolved.append(f"- `{c}` → `{by_addr[caddr]['dem']}`")
                else:
                    resolved.append(f"- `{c}`")
            else:
                resolved.append(f"- `{c}`")
        offsets = sorted({int(o, 0) for o in THIS_OFF_RE.findall(body)})
        md.append(f"- **Oracle source:** `{fname}`")
        if offsets:
            md.append(f"- **`this` (`r3`) offsets:** " + ", ".join(f"`+0x{o:X}`" for o in offsets[:30]))
        if resolved:
            md.append("- **Callees:**")
            md.extend("  " + r for r in resolved[:25])
        clipped = "\n".join(body.splitlines()[:140])
        if len(body.splitlines()) > 140:
            clipped += "\n// ... (truncated; inspect source file for remainder)"
        md += ["", "```cpp", clipped, "```", ""]
    return "\n".join(md)


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--repo", type=Path, required=True, help="Target semantic/<Game>/decomp directory")
    ap.add_argument("--recomp-src", type=Path, required=True, help="Path to read-only recomp/src directory")
    ap.add_argument("--class", dest="cls_name", default=None, help="Match exact C++ class prefix (e.g. D3InputMethod)")
    ap.add_argument("--match", default=None, help="Regex match against demangled or mangled symbol")
    ap.add_argument("--addr", default=None, help="Single guest address (e.g. 0x02001000)")
    ap.add_argument("--limit", type=int, default=8, help="Max functions to pack (default: 8)")
    ap.add_argument("--out", type=Path, default=None, help="Optional Markdown output path")
    args = ap.parse_args()

    rows, by_addr = load_symbols(args.repo.resolve() / "config" / "symbol_addrs.txt")
    if args.addr:
        target = int(args.addr, 0)
        selected = [by_addr[target]] if target in by_addr else []
    elif args.cls_name:
        pfx = f"{args.cls_name}::"
        selected = [r for r in rows if r["dem"].startswith(pfx) or pfx in r["dem"]]
    elif args.match:
        rx = re.compile(args.match, re.I)
        selected = [r for r in rows if rx.search(r["dem"]) or rx.search(r["name"])]
    else:
        ap.error("Specify one of --class, --match, or --addr")

    selected.sort(key=lambda r: (r["size"] or 999999, r["addr"]))
    selected = selected[: max(1, args.limit)]
    if not selected:
        print("[ppc_fnpack] no matching symbols found")
        return 1

    bodies = extract_oracle_bodies(args.recomp_src.resolve(), {r["addr"] for r in selected})
    md = build_pack_markdown(selected, by_addr, bodies)
    if args.out:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        args.out.write_text(md, encoding="utf-8")
        print(f"[ppc_fnpack] wrote {args.out} | functions={len(selected)} oracle_bodies={len(bodies)}")
    else:
        print(md)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
