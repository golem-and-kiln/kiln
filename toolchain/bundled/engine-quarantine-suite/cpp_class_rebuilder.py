#!/usr/bin/env python3
"""C++ Class & Method Map Rebuilder (`cpp_class_rebuilder.py`).

Parses demangled C++ signatures inside `config/symbol_addrs.txt` to group
constructors, destructors, UnrealScript `exec*`/`event*` thunks, and regular
methods per class, emitting `docs/class_map.json` and `docs/studio_classes.md`.
"""
from __future__ import annotations

import argparse
import collections
import json
import re
from pathlib import Path
from typing import Any

SYM_RE = re.compile(r"^([A-Za-z_]\w*)\s*=\s*(0x[0-9A-Fa-f]+)\s*;(.*)$")
SIZE_RE = re.compile(r"\bsize:(0x[0-9A-Fa-f]+|\d+)", re.I)
DEM_RE = re.compile(r"\bdem:(.*)$")
BUCKET_RE = re.compile(r"\bbucket:(\S+)")
QUARANTINE_MARKERS = ("engine_quarantined", "middleware_quarantined", "sdk_quarantined", "crt_quarantined")


def split_class_and_method(dem: str) -> tuple[str, str]:
    clean = dem.strip()
    if "::" in clean:
        head, tail = clean.split("::", 1)
        cls = head.split()[-1].lstrip("*&")
        cls = re.sub(r"<.*>", "", cls)
        method = tail.split("(", 1)[0].strip()
        return cls or "global", method or tail
    name = clean.split("(", 1)[0].split()[-1].lstrip("*&")
    return "global", name


def classify_method_kind(mangled: str, method: str) -> str:
    if "__ct" in mangled:
        return "ctor"
    if "__dt" in mangled:
        return "dtor"
    if method.startswith("exec"):
        return "script_exec"
    if method.startswith("event"):
        return "script_event"
    return "method"


def build_class_map(repo: Path, only_studio: bool = False) -> dict[str, Any]:
    sym_path = repo / "config" / "symbol_addrs.txt"
    if not sym_path.is_file():
        raise FileNotFoundError(f"symbol_addrs.txt not found: {sym_path}")

    classes: dict[str, dict[str, Any]] = {}
    for line in sym_path.read_text(encoding="utf-8", errors="replace").splitlines():
        m = SYM_RE.match(line)
        if not m:
            continue
        name, addr_str, rest = m.group(1), m.group(2), m.group(3)
        low_rest = rest.lower()
        if "type:func" not in low_rest:
            continue
        is_quarantined = any(q in low_rest for q in QUARANTINE_MARKERS)
        if only_studio and is_quarantined:
            continue

        sm = SIZE_RE.search(rest)
        sz = int(sm.group(1), 0) if sm else 0
        dm = DEM_RE.search(rest)
        dem = dm.group(1).strip() if dm else name
        bm = BUCKET_RE.search(rest)
        bucket = bm.group(1) if bm else "unknown"

        cls, method = split_class_and_method(dem)
        kind = classify_method_kind(name, method)

        entry = classes.setdefault(cls, {
            "class": cls,
            "bucket": bucket,
            "quarantined": is_quarantined,
            "method_count": 0,
            "total_bytes": 0,
            "kinds": collections.Counter(),
            "methods": [],
        })
        entry["method_count"] += 1
        entry["total_bytes"] += sz
        entry["kinds"][kind] += 1
        entry["methods"].append({
            "symbol": name,
            "address": addr_str,
            "size": sz,
            "method": method,
            "kind": kind,
            "signature": dem,
        })

    rows = sorted(classes.values(), key=lambda c: (-c["method_count"], -c["total_bytes"], c["class"]))
    for row in rows:
        row["kinds"] = dict(row["kinds"])
        row["methods"].sort(key=lambda mt: (mt["size"], mt["address"]))

    return {
        "repo": str(repo),
        "only_studio": only_studio,
        "class_count": len(rows),
        "function_count": sum(r["method_count"] for r in rows),
        "total_bytes": sum(r["total_bytes"] for r in rows),
        "classes": rows,
    }


def write_docs(repo: Path, cmap: dict[str, Any]) -> None:
    docs_dir = repo / "docs"
    docs_dir.mkdir(parents=True, exist_ok=True)
    (docs_dir / "class_map.json").write_text(json.dumps(cmap, indent=2) + "\n", encoding="utf-8")

    md = [
        f"# Studio C++ Class Roadmap — {repo.parent.name}",
        "",
        f"- **Classes indexed:** `{cmap['class_count']:,}` (`only_studio={cmap['only_studio']}`)",
        f"- **Methods indexed:** `{cmap['function_count']:,}` (`{cmap['total_bytes'] / (1024*1024):.2f}` MiB)",
        "",
        "Pick smaller classes first (bottom-up) and run `ppc_fnpack.py --class <Name>` to extract oracle packs + `DT_HOOK` stubs.",
        "",
        "| Class | Bucket | Methods | Code Bytes | Ctors/Dtors | Exec/Event |",
        "| :--- | :--- | ---: | ---: | ---: | ---: |",
    ]
    for row in cmap["classes"][:120]:
        k = row["kinds"]
        cd = f"{k.get('ctor', 0)}/{k.get('dtor', 0)}"
        ee = f"{k.get('script_exec', 0)}/{k.get('script_event', 0)}"
        md.append(f"| `{row['class']}` | `{row['bucket']}` | {row['method_count']:,} | {row['total_bytes']:,} | {cd} | {ee} |")
    (docs_dir / "studio_classes.md").write_text("\n".join(md) + "\n", encoding="utf-8")


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--repo", type=Path, required=True, help="Target semantic/<Game>/decomp directory")
    ap.add_argument("--only-studio", action="store_true", help="Exclude engine/middleware/SDK/CRT quarantined classes")
    ap.add_argument("--emit-docs", action="store_true", help="Write docs/class_map.json and docs/studio_classes.md")
    args = ap.parse_args()

    repo = args.repo.resolve()
    cmap = build_class_map(repo, only_studio=args.only_studio)
    if args.emit_docs:
        write_docs(repo, cmap)
    print(
        f"[cpp_class_rebuilder] classes={cmap['class_count']:,} "
        f"functions={cmap['function_count']:,} bytes={cmap['total_bytes']:,} "
        f"({cmap['total_bytes'] / (1024*1024):.2f} MiB)"
    )
    for row in cmap["classes"][:10]:
        print(f"  - {row['class']}: {row['method_count']} methods ({row['total_bytes']:,} B)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
