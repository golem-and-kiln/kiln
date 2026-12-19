#!/usr/bin/env python3
r"""
ps2_coldboot_doctor.py — Automated PS2 Build, Cold-Boot Smoke & Blocker Doctor
==============================================================================
Part of the 4-Pillar Zero-Spin Cold-Boot Pipeline (`PlayStation 2/utilities/PS2_Intake/scripts/`).

For any ingested PlayStation 2 game in `PlayStation 2/games/<Game Title>/`:
  1. Ensures `decomp/src/sdk_auto_bindings.cpp` is generated via `sdk_signature_hunter.py`.
  2. Seeds `decomp/CMakeLists.txt` (Unity-Build + isolated overrides) if missing.
  3. Incrementally builds `decomp/build/<target>.exe` against shared `PS2Recomp`.
  4. Runs a bounded cold-boot verification pass (`PS2X_SMOKE_SECONDS`,
     `PS2X_SMOKE_SCREENSHOT`, `PS2X_COLDBOOT_REPORT`) with CWD inside `decomp/build/`
     so zero loose files ever pollute `games/<Game Title>/`.
  5. Evaluates all 7 cold-boot stages, writes `decomp/docs/COLDBOOT_REPORT.json` +
     `decomp/docs/coldboot_last.log`, updates `decomp/observer_telemetry.json`, and
     prints a concise scorecard.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

SCRIPTS_DIR = Path(__file__).resolve().parent
UTILITIES_DIR = SCRIPTS_DIR.parent.parent
PS2_ROOT = UTILITIES_DIR.parent
GAMES_DIR = PS2_ROOT / "games"
SDK_HUNTER = UTILITIES_DIR / "PS2_Macro" / "sdk_signature_hunter.py"
OBSERVER_SCRIPT = UTILITIES_DIR / "PS2_Observer" / "ps2_observer.py"

CMAKE_TEMPLATE = """cmake_minimum_required(VERSION 3.21)

project({proj_name} VERSION 0.1.0 LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_EXPORT_COMPILE_COMMANDS ON)

get_filename_component(GAME_DECOMP_DIR "${{CMAKE_CURRENT_SOURCE_DIR}}" ABSOLUTE)
get_filename_component(GAME_ROOT_DIR "${{GAME_DECOMP_DIR}}/.." ABSOLUTE)
get_filename_component(PS2_HUB_DIR "${{GAME_ROOT_DIR}}/../.." ABSOLUTE)

set(GAME_RECOMP_SRC_DIR "${{GAME_ROOT_DIR}}/recomp/src")
set(GAME_DECOMP_SRC_DIR "${{GAME_DECOMP_DIR}}/src")
set(GAME_BOOT_ELF "${{GAME_ROOT_DIR}}/recomp/disc/{boot_elf_rel}")

set(PS2_RECOMP_ROOT "${{PS2_HUB_DIR}}/utilities/PS2Recomp")
set(PS2_RUNTIME_ROOT "${{PS2_RECOMP_ROOT}}/ps2xRuntime")
set(PS2_IOP_ROOT "${{PS2_RECOMP_ROOT}}/ps2xIOP")
set(PS2_SHARED_BUILD "${{PS2_RECOMP_ROOT}}/out/build")

option(GAME_UNITY_BUILD "Batch vanilla recompiled C++ TUs with CMake Unity Build" ON)
set(GAME_UNITY_BATCH_SIZE 64 CACHE STRING "Unity build batch size")
option(GAME_ENABLE_DEBUG_UI "Enable Raylib + ImGui PS2 Runtime Debug Panel" ON)

file(GLOB GAME_OVERRIDE_CPP CONFIGURE_DEPENDS "${{GAME_DECOMP_SRC_DIR}}/*.cpp")
set(GAME_OVERRIDE_NAMES "")
foreach(override_path IN LISTS GAME_OVERRIDE_CPP)
    get_filename_component(override_name "${{override_path}}" NAME)
    list(APPEND GAME_OVERRIDE_NAMES "${{override_name}}")
endforeach()

file(GLOB GAME_VANILLA_CPP CONFIGURE_DEPENDS "${{GAME_RECOMP_SRC_DIR}}/*.cpp")
set(GAME_ACTIVE_RECOMP_CPP "")
foreach(vanilla_path IN LISTS GAME_VANILLA_CPP)
    get_filename_component(vanilla_name "${{vanilla_path}}" NAME)
    list(FIND GAME_OVERRIDE_NAMES "${{vanilla_name}}" override_idx)
    if(override_idx LESS 0)
        list(APPEND GAME_ACTIVE_RECOMP_CPP "${{vanilla_path}}")
    endif()
endforeach()

add_executable({exe_name}
    "${{PS2_RUNTIME_ROOT}}/src/main.cpp"
    ${{GAME_OVERRIDE_CPP}}
    ${{GAME_ACTIVE_RECOMP_CPP}}
)

foreach(reg_candidate IN ITEMS
    "${{GAME_DECOMP_SRC_DIR}}/register_functions.cpp"
    "${{GAME_RECOMP_SRC_DIR}}/register_functions.cpp")
    if(EXISTS "${{reg_candidate}}")
        set_source_files_properties("${{reg_candidate}}" PROPERTIES
            SKIP_UNITY_BUILD_INCLUSION TRUE
            SKIP_PRECOMPILE_HEADERS TRUE
            COMPILE_OPTIONS "$<$<NOT:$<CXX_COMPILER_ID:MSVC>>:-O0>"
        )
    endif()
endforeach()

set_source_files_properties("${{PS2_RUNTIME_ROOT}}/src/main.cpp" PROPERTIES
    SKIP_UNITY_BUILD_INCLUSION TRUE
    SKIP_PRECOMPILE_HEADERS TRUE
)

foreach(override_src IN LISTS GAME_OVERRIDE_CPP)
    set_source_files_properties("${{override_src}}" PROPERTIES
        SKIP_UNITY_BUILD_INCLUSION TRUE
        SKIP_PRECOMPILE_HEADERS TRUE
    )
endforeach()

if(GAME_ENABLE_DEBUG_UI)
    target_sources({exe_name} PRIVATE "${{PS2_RUNTIME_ROOT}}/src/lib/ps2_debug_panel.cpp")
    set_source_files_properties("${{PS2_RUNTIME_ROOT}}/src/lib/ps2_debug_panel.cpp" PROPERTIES
        SKIP_UNITY_BUILD_INCLUSION TRUE
        SKIP_PRECOMPILE_HEADERS TRUE
    )
    target_compile_definitions({exe_name} PRIVATE PS2X_ENABLE_DEBUG_UI=1)
endif()

if(GAME_UNITY_BUILD)
    set_target_properties({exe_name} PROPERTIES
        UNITY_BUILD ON
        UNITY_BUILD_BATCH_SIZE "${{GAME_UNITY_BATCH_SIZE}}"
    )
endif()

target_include_directories({exe_name} PRIVATE
    "${{GAME_DECOMP_SRC_DIR}}"
    "${{GAME_DECOMP_DIR}}"
    "${{GAME_RECOMP_SRC_DIR}}"
    "${{PS2_RUNTIME_ROOT}}/include"
    "${{PS2_RUNTIME_ROOT}}/src/lib/Kernel"
    "${{PS2_IOP_ROOT}}/include"
    "${{PS2_SHARED_BUILD}}/_deps/raylib-src/src"
    "${{PS2_SHARED_BUILD}}/_deps/imgui-src"
    "${{PS2_SHARED_BUILD}}/_deps/rlimgui-src"
)

target_compile_definitions({exe_name} PRIVATE
    PS2_RUNTIME_LOGS=1
    PS2X_ENABLE_IOP_RPC_TRACE=1
    PS2X_DEFAULT_BOOT_ELF="${{GAME_BOOT_ELF}}"
)

if(NOT MSVC)
    target_compile_options({exe_name} PRIVATE -msse4.1 -femulated-tls -Wno-unused-variable -Wno-unused-but-set-variable)
    target_link_options({exe_name} PRIVATE -femulated-tls -Wl,--stack,67108864)
endif()

target_precompile_headers({exe_name} PRIVATE
    "${{PS2_RUNTIME_ROOT}}/include/ps2_runtime_macros.h"
    "${{PS2_RUNTIME_ROOT}}/include/ps2_runtime.h"
    "${{GAME_RECOMP_SRC_DIR}}/ps2_recompiled_functions.h"
    "${{GAME_RECOMP_SRC_DIR}}/ps2_recompiled_stubs.h"
    "${{PS2_RUNTIME_ROOT}}/include/ps2_syscalls.h"
    "${{PS2_RUNTIME_ROOT}}/include/ps2_stubs.h"
)

set(GAME_LINK_LIBS
    "${{PS2_SHARED_BUILD}}/ps2xRuntime/libps2_runtime.a"
    "${{PS2_SHARED_BUILD}}/ps2xIOP/libps2_iop.a"
)
if(GAME_ENABLE_DEBUG_UI)
    list(APPEND GAME_LINK_LIBS
        "${{PS2_SHARED_BUILD}}/ps2xRuntime/librlImGui.a"
        "${{PS2_SHARED_BUILD}}/ps2xRuntime/libimgui.a"
    )
endif()
list(APPEND GAME_LINK_LIBS
    "${{PS2_SHARED_BUILD}}/_deps/raylib-build/raylib/libraylib.a"
    winmm gdi32 opengl32 user32 shell32 ole32 advapi32 ws2_32 bcrypt secur32 pthread
)
target_link_libraries({exe_name} PRIVATE ${{GAME_LINK_LIBS}})
"""


def resolve_game_dir(arg: str) -> Path:
    cand = Path(arg)
    if cand.is_dir() and (cand / "decomp").exists():
        return cand.resolve()
    by_title = GAMES_DIR / arg
    if by_title.is_dir():
        return by_title.resolve()
    raise FileNotFoundError(f"Could not find PS2 game directory for '{arg}' under {GAMES_DIR}")


def detect_boot_elf_rel(game_dir: Path) -> str:
    disc_dir = game_dir / "recomp" / "disc"
    summary_file = game_dir / "decomp" / "docs" / "elf_summary.json"
    if summary_file.exists():
        elf_name = json.loads(summary_file.read_text(encoding="utf-8")).get("elf_name", "")
        if elf_name and (disc_dir / elf_name).exists():
            return elf_name
    for f in sorted(disc_dir.rglob("*")):
        if f.is_file() and f.read_bytes()[:4] == b"\x7fELF" and not f.name.upper().endswith(".IRX"):
            return f.relative_to(disc_dir).as_posix()
    raise RuntimeError(f"Boot ELF not found in {disc_dir}")


def ensure_cmake_lists(game_dir: Path) -> Path:
    cmake_file = game_dir / "decomp" / "CMakeLists.txt"
    if cmake_file.exists():
        return cmake_file
    slug = re.sub(r"[^A-Za-z0-9]+", "_", game_dir.name).strip("_") or "ps2_game"
    exe_name = slug.lower()
    boot_rel = detect_boot_elf_rel(game_dir)
    cmake_file.write_text(
        CMAKE_TEMPLATE.format(
            proj_name=f"{slug}_Decomp",
            exe_name=exe_name,
            boot_elf_rel=boot_rel,
        ),
        encoding="utf-8",
    )
    return cmake_file


def detect_exe_path(decomp_dir: Path) -> Path:
    cmake_txt = (decomp_dir / "CMakeLists.txt").read_text(encoding="utf-8", errors="ignore")
    m = re.search(r"add_executable\(\s*([A-Za-z0-9_-]+)", cmake_txt)
    target = m.group(1) if m else "game"
    return decomp_dir / "build" / f"{target}.exe"


def run_doctor(game_dir: Path, seconds: int, skip_build: bool, skip_sdk_hunt: bool) -> int:
    decomp_dir = game_dir / "decomp"
    docs_dir = decomp_dir / "docs"
    build_dir = decomp_dir / "build"
    docs_dir.mkdir(parents=True, exist_ok=True)
    build_dir.mkdir(parents=True, exist_ok=True)

    if not skip_sdk_hunt and SDK_HUNTER.exists():
        subprocess.run([sys.executable, str(SDK_HUNTER), str(game_dir)], check=True)

    ensure_cmake_lists(game_dir)

    if not skip_build:
        t0 = time.perf_counter()
        if not (build_dir / "build.ninja").exists():
            print(f"[ColdBoot Doctor] Configuring CMake in {build_dir}...")
            subprocess.run(
                ["cmake", "-S", str(decomp_dir), "-B", str(build_dir), "-G", "Ninja", "-DCMAKE_BUILD_TYPE=Release"],
                check=True,
            )
        print(f"[ColdBoot Doctor] Building executable in {build_dir}...")
        subprocess.run(["cmake", "--build", str(build_dir), "--parallel"], check=True)
        print(f"[ColdBoot Doctor] Build finished in {time.perf_counter() - t0:.2f}s")

    exe_path = detect_exe_path(decomp_dir)
    if not exe_path.exists():
        print(f"[ERROR] Built executable not found at {exe_path}", file=sys.stderr)
        return 1

    boot_rel = detect_boot_elf_rel(game_dir)
    boot_elf = game_dir / "recomp" / "disc" / boot_rel
    report_path = docs_dir / "COLDBOOT_REPORT.json"
    screenshot_path = docs_dir / "coldboot_screenshot.png"
    log_path = docs_dir / "coldboot_last.log"

    if report_path.exists():
        report_path.unlink()

    env = os.environ.copy()
    winlibs_bin = Path(
        r"R:\.application\Antigravity\Data\AppData\Local\Microsoft\WinGet\Packages"
        r"\BrechtSanders.WinLibs.POSIX.UCRT.LLVM_Microsoft.Winget.Source_8wekyb3d8bbwe\mingw64\bin"
    )
    if winlibs_bin.is_dir() and str(winlibs_bin).lower() not in env.get("PATH", "").lower():
        env["PATH"] = f"{winlibs_bin};{env.get('PATH', '')}"
    env["PS2X_SMOKE_SECONDS"] = str(seconds)
    env["PS2X_SMOKE_SCREENSHOT"] = str(screenshot_path)
    env["PS2X_COLDBOOT_REPORT"] = str(report_path)

    print(f"[ColdBoot Doctor] Launching {exe_path.name} ({seconds}s cold-boot verification)...")
    proc = subprocess.run(
        [str(exe_path), str(boot_elf)],
        cwd=str(build_dir),
        env=env,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace",
        timeout=max(30, seconds + 25),
    )
    log_path.write_text(proc.stdout or "", encoding="utf-8")

    # Enforce strict 2-folder rule on games/<Title>/
    for item in game_dir.iterdir():
        if item.is_file():
            item.unlink(missing_ok=True)

    if not report_path.exists():
        print(f"[ColdBoot Doctor] ERROR: {exe_path.name} exited (rc={proc.returncode}) without writing COLDBOOT_REPORT.json!")
        tail = "\n".join((proc.stdout or "").splitlines()[-25:])
        print(tail)
        return 2

    rpt: dict[str, Any] = json.loads(report_path.read_text(encoding="utf-8"))
    stages = rpt.get("stages", {})

    # Update observer_telemetry.json with coldboot block
    telem_file = decomp_dir / "observer_telemetry.json"
    if telem_file.exists():
        telem = json.loads(telem_file.read_text(encoding="utf-8"))
        telem["coldboot"] = {
            "checked_at": datetime.now(timezone.utc).isoformat(),
            "verdict": rpt.get("verdict"),
            "vsync_ticks": rpt.get("vsync_ticks"),
            "gif_copies": rpt.get("gif_copies"),
            "gs_writes": rpt.get("gs_writes"),
            "stages": stages,
        }
        telem_file.write_text(json.dumps(telem, indent=2) + "\n", encoding="utf-8")

    print("=" * 74)
    print(f"[ColdBoot Scorecard] {game_dir.name} -> Verdict: {rpt.get('verdict')} (rc={proc.returncode})")
    print(
        f"  Stages : ELF={stages.get('elf_loaded')} | SIF={stages.get('sif_init')} | "
        f"IOP_MODS={stages.get('iop_modules_loaded')} | ZERO_UNBOUND_RPC={stages.get('zero_unbound_rpcs')} | "
        f"DISC_OPEN={stages.get('disc_asset_opened')} | GS_INIT={stages.get('gs_display_configured')} | "
        f"FRAMES={stages.get('frames_rendering')}"
    )
    print(
        f"  Metrics: last_pc={rpt.get('last_pc')} last_ra={rpt.get('last_ra')} "
        f"vsync={rpt.get('vsync_ticks')} dma={rpt.get('dma_starts')} "
        f"gif={rpt.get('gif_copies')} gsw={rpt.get('gs_writes')} vif={rpt.get('vif_writes')} "
        f"dispfb1={rpt.get('dispfb1')} display1={rpt.get('display1')}"
    )
    print(f"  IOP    : loaded={rpt.get('loaded_iop_modules')} | failed={rpt.get('failed_iop_modules')}")
    print(f"  RPCs   : bound={len(rpt.get('bound_rpc_sids', []))} | unbound={rpt.get('unbound_rpc_sids')}")
    print(f"  Disc   : cd_files_opened={[f['key'] for f in rpt.get('cd_files_opened', [])[:8]]}")
    if rpt.get("missing_branch_targets"):
        print(f"  Missing: {rpt.get('missing_branch_targets')[:8]}")
    print(f"  Threads: {len(rpt.get('active_threads', []))} active -> {rpt.get('active_threads', [])[:4]}")
    print("=" * 74)
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Automated PS2 Cold-Boot Verification & Blocker Doctor.")
    parser.add_argument("--game", required=True, help="Game title in PlayStation 2/games/ or path to game folder")
    parser.add_argument("--seconds", type=int, default=8, help="Smoke execution window in seconds (default: 8)")
    parser.add_argument("--skip-build", action="store_true", help="Skip CMake build step")
    parser.add_argument("--skip-sdk-hunt", action="store_true", help="Skip sdk_signature_hunter step")
    args = parser.parse_args()

    game_dir = resolve_game_dir(args.game)
    return run_doctor(game_dir, args.seconds, args.skip_build, args.skip_sdk_hunt)


if __name__ == "__main__":
    raise SystemExit(main())
