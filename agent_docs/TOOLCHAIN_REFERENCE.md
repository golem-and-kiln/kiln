# Toolchain Reference (`toolchain/`)

Always read `golem_context.json` → `toolchain[]` for the exact resolved `path` and `status` (`Installed`, `BundledReady`, `DetectedExternal`, `NotInstalled`) on the user's machine.

- Managed downloads live in `toolchain/<scope>/<id>/`
- Built-in Golem scripts live in `toolchain/bundled/<id>/`
- External user-linked tools are stored in `golem_toolchain_links.json`
- **On-Demand Installation (`download_tools_as_needed`):** By default (`true`), users do not have to pre-download tools before starting a task. If a required toolchain tool is `NotInstalled`, run `Kiln.exe --ensure-toolchain <n64|ps1|ps2|psp|psvita|wiiu|pc|shared|all>` (or `Kiln.exe --install-tool <id>`) so Kiln downloads, installs, and dependency-sorts them via its multi-stream downloader before proceeding.

## Baseline (`shared`) — Required Core & Cross-Platform Optionals

| Tool ID | Name | Status | Purpose & When to Use |
| :--- | :--- | :--- | :--- |
| `llvm-mingw` | **LLVM-MinGW (Clang C99/C++)** | Required | Host compiler (`clang.exe`, `clang++.exe`, `lld`). Compiles `decomp/src/` C99 units with `-Wall -Wextra -Werror`, builds `recomp/` Truth Oracles, and compiles native PC ports. |
| `cmake` | **CMake** | Required | Generates Ninja/Make build files for `recomp/`, `RT64`, `PsyCross`, `PS2Recomp`, and native `pc port/` builds. |
| `ninja` | **Ninja** | Required | Fast parallel build runner invoked by CMake (`cmake -G Ninja`). |
| `uv` | **uv** | Required | Fast portable Python 3.12 runtime and package manager (`uv.exe`). Runs Python RE scripts without relying on global system Python. |
| `python-re` | **Python RE Packages** | Required | `capstone`, `keystone-engine`, `pefile`, `pyelftools`, `pycparser`, `psutil`, `toml`, `colorama`, `pyyaml` used by intake, ELF/PE inspection, and bridge scripts. |
| `golem-semantic-scripts` | **Kiln Semantic Suite** *(Bundled)* | Required | Built-in scripts (`semantic_verify.py` w/ `--doctor`, `--dry-run`, `--check-format`, `standards 2026-12-24.1`, `audit_all_decomps.py`, `semantic_bridge_gen.py`, `fnpack.py`, `namepack.py`) for verification, batch re-scoring, ABI bridges, and function/symbol packs. |
| `sdl2` | **SDL2 Dev Libraries** | Optional | Cross-platform windowing, input, and audio headers/libs for native PC ports across N64, PS1, PS2, and PC. |
| `git` | **MinGit** | Optional | Portable Git CLI (`git.exe`) when system Git isn't available for cloning submodules or clean-room `exports/`. |
| `m2c` | **m2c (`m2c.py`)** | Optional (auto on consoles) | Translates MIPS (`R3000A`, `VR4300`, `EE R5900`) and PowerPC (`arch_ppc.py`) assembly functions into initial C drafts. |
| `engine-quarantine-suite` | **7th-Gen C++ & Engine Quarantine Suite** *(Bundled)* | Required | Built-in `engine_quarantine.py` (3-tier Studio vs. Engine/Middleware vs. SDK quarantine), `cpp_class_rebuilder.py` (C++ class/method roadmap), and `ppc_fnpack.py` (PowerPC Espresso oracle pack + `DT_HOOK` generator). |

## Nintendo 64 (`n64`)

| Tool ID | Name | Status | Purpose & When to Use |
| :--- | :--- | :--- | :--- |
| `n64-python` | **N64 Splitters** | Required | `splat64[mips]`, `spimdisasm`, `rabbitizer`, `n64img`, `pygfxd`, `crunch64` — splits N64 ROMs into assembly/data segments and disassembles VR4300 instructions. |
| `n64recomp` | **N64Recomp & RSPRecomp** | Required | Static N64-to-C recompilers (`N64Recomp.exe`, `RSPRecomp.exe`). Lift the retail ROM and custom RSP microcodes (e.g. MusyX) into `semantic/<RomName>/recomp/src/` and `pc port/`. |
| `n64-intake` | **N64 Intake & Bootstrap** *(Bundled)* | Required | `n64_rom_inspector.py` and `n64_semantic_bootstrap.py` — non-destructive ROM header/CIC inspection and S0 scaffolding into `semantic/<RomName>/`. |
| `n64modernruntime` | **N64ModernRuntime** | Optional (ports) | `ultramodern` + `librecomp` runtime libraries for building native Windows N64 PC ports in `pc port/<RomName>/`. |
| `rt64` | **RT64** | Optional (ports) | Modern Vulkan/SPIR-V N64 RDP/RSP hardware renderer integrated into `pc port/<RomName>/` for native widescreen, high-res, and high-FPS PC builds. |

## PlayStation 1 (`ps1`)

| Tool ID | Name | Status | Purpose & When to Use |
| :--- | :--- | :--- | :--- |
| `psxiso` | **mkpsxiso / dumpsxiso** | Required | Extracts `.bin`/`.cue` disc images cleanly with LBA preservation into read-only intake (`PS-X EXE` + overlay `.BIN` files). |
| `ps1-intake-codex` | **PS1 Intake & Codex** *(Bundled)* | Required | `ps1_exe_inspector.py`, `ps1_semantic_bootstrap.py`, `ps1_codex.py` — inspects PS-X EXEs/overlays and bootstraps `semantic/<RomName>/`. |
| `psycross` | **PsyCross** | Optional (ports) | Open-source Psy-Q hardware abstraction layer (GPU, SPU audio, pad input, BIOS/CD) used to build native PS1 PC ports in `pc port/<RomName>/`. |

## PlayStation 2 (`ps2`)

| Tool ID | Name | Purpose & When to Use |
| :--- | :--- | :--- |
| `ps2recomp` | **PS2Recomp** | Static EE R5900 recompiler (`ps2_recomp.exe`, `ps2_analyzer.exe`) + runtime. Lifts the PS2 ELF into `semantic/<RomName>/recomp/src/` as the Truth Oracle. |
| `ps2-chd` | **PS2 CHD Tools** *(Bundled)* | `chd2iso.exe` and `chd_iso_peek.exe` — reads `.chd`/`.iso` PS2 images non-destructively to inspect/extract the main ELF (`SLUS_*`, `SLES_*`, `SLPS_*`) and `.irx` IOP modules. |
| `ps2-intake-macro` | **PS2 Intake, Macro & Peripherals** *(Bundled)* | `ps2_decomp_bootstrap.py`, `ps2_macro_decompiler.py`, and `PS2_Peripherals` — bootstraps PS2 `semantic/` workspaces, macro-lifts EE routines, and wires peripheral shims. |

## PlayStation Portable (`psp`)

| Tool ID | Name | Status | Purpose & When to Use |
| :--- | :--- | :--- | :--- |
| `psp-intake` | **PSP UMD/CSO Intake & Inspector** *(Bundled)* | Required | `psp_umd_inspector.py` — non-destructive `.cso`/`.iso` inspection, `PARAM.SFO` parsing, `~PSP`/ELF classification, and clean CSO-to-ISO expansion (`--decompress-iso`). |
| `maxcso` | **MaxCSO (.cso / .zso Compressor & Extractor)** | Optional | `unknownbrackets/maxcso` lossless converter between compressed `.cso`/`.zso` images and raw `.iso` UMDs. |
| `portablekit` | **PortableKit (PSP Static Recompiler & Runtime)** | Optional | `TeamGDB/PortableKit` static recompiler and SDL3/Vulkan runtime framework for turning PSP MIPS Allegrex titles into native executables. |
| `the-3rd-birthday-recomp` | **The 3rd Birthday Recomp (PSP Native Port)** | Optional | `BasedYuki/the-3rd-birthday-recomp` static recompilation runtime/build kit for `ULUS10567` with Vulkan rendering, mouse/right-stick aim, and 60+ FPS. |
| `nakagawa-recomp` | **Nakagawa Recomp (PSP Static Recompiler)** | Optional | `Jstar269/Nakagawa-Recomp` general PSP static recompilation platform for widescreen, high-resolution, and 60 FPS native builds. |
| `ppsspp` | **PPSSPP (PSP Reference Emulator & Debugger)** | Optional | Official PPSSPP emulator — verifies UMD behavior, manages saves, and acts as a live reference oracle and debugger. |

## PlayStation Vita (`psvita`)

| Tool ID | Name | Status | Purpose & When to Use |
| :--- | :--- | :--- | :--- |
| `psvita-intake` | **PS Vita Package & SELF Inspector** *(Bundled)* | Required | `psvita_pkg_inspector.py` — non-destructive `.zip`/`.vpk`/folder inspection, `PARAM.SFO`/DLC listing, NoNpDrm detection, and `eboot.bin`/`.suprx` SELF/ELF classification. |
| `project-nativ` | **Project Nativ (PS Vita Native Recomp Runner)** | Optional | `TheLostPantheon/nativ` native PS Vita recompilation runner turning user-supplied Vita titles and firmware into desktop executables. |
| `vita-recomp-kit` | **vita-recomp-kit (PS Vita ARMv7 Static Recompiler)** | Optional | `vita-recomps/vita-recomp-kit` shared toolchain for ahead-of-time ARMv7-to-C++ static recompilation of PS Vita titles. |
| `vita3k` | **Vita3K (PS Vita Reference Emulator)** | Optional | Official Vita3K PlayStation Vita emulator — verifies NoNpDrm/VPK packages and acts as a live reference oracle. |

## Wii U (`wiiu`)

| Tool ID | Name | Status | Purpose & When to Use |
| :--- | :--- | :--- | :--- |
| `wiiu-intake` | **Wii U RPX Intake & Inspector** *(Bundled)* | Required | `wiiu_rpx_inspector.py` — non-destructive ELF32 big-endian RPX/RPL inspection, `SHF_RPL_ZLIB` decompression, Cafe OS `.fimport_*`/`.dimport_*` listing, and `symbol_addrs.txt` recovery. |
| `zarchive` | **ZArchive (.wua Extractor & Reader)** | Required | Exzap's ZArchive tool (`zarchive.exe` on Windows, source archive on Linux) for validating and extracting compressed Wii U `.wua` archives cleanly read-only. |
| `devils-third-recomp` | **dt-port / dt_recomp (Wii U PPC Recomp)** | Optional | `SideKickSpam/devils-third-recomp` release bundle (`dt_port` + `DevilsThirdSetup` for PowerPC Espresso static recompilation & Vulkan/SDL3 runtime). |
| `cemu` | **Cemu (Wii U Emulator & .wua Converter)** | Optional | Official Cemu Wii U emulator — converts Wii U title dumps to `.wua`, manages saves/updates, and acts as a live reference oracle. |
| `decomp-toolkit` | **decomp-toolkit (`dtk`)** | Optional | `encounter/decomp-toolkit` single-binary PowerPC ELF/DOL/REL disassembler, symbol splitter, and section analyzer. |
| `xenonrecomp` | **XenonRecomp** | Optional | `hedge-dev/XenonRecomp` PowerPC-to-C++ static recompiler (upstream parent of `dt_recomp` for Xbox 360 / Espresso / Xenon workflows). |

Quick 7th-gen+ studio-isolation workflow:
```bash
python3 "toolchain/bundled/engine-quarantine-suite/engine_quarantine.py" --repo "semantic/<Game>/decomp"
python3 "toolchain/bundled/engine-quarantine-suite/cpp_class_rebuilder.py" --repo "semantic/<Game>/decomp" --only-studio --emit-docs
python3 "toolchain/bundled/engine-quarantine-suite/ppc_fnpack.py" --repo "semantic/<Game>/decomp" --recomp-src "semantic/<Game>/recomp/src" --class <ClassName> --limit 8 --out "semantic/<Game>/decomp/build/pack_<ClassName>.md"
```

## Windows PC (`pc`)

| Tool ID | Name | Status | Purpose |
| :--- | :--- | :--- | :--- |
| `ghidra` | **Ghidra** | Required | NSA reverse-engineering suite (`analyzeHeadless.bat`, `ghidraRun.bat`) for headless PE/DLL disassembly, type recovery, and Win32 lifting. |
| `jdk` | **OpenJDK 25 LTS** | Required | Portable Java 25 runtime (`java.exe`) required by Ghidra 12.2+ headless and GUI sessions (Amazon Corretto CDN with Adoptium Temurin fallback). |
| `pc-pipeline-scripts` | **PC Decomp Pipeline** *(Bundled)* | Required | `ghidra_headless_analyze.py`, `macro_decompiler.py`, `mod_readiness_builder.py`, `pc_tu_and_quality_scanner.py` (reads frozen binaries from `semantic/<Game>/intake/` and archived silos in `vault/pc/games/`), plus `templates/proxy_mod_starter/` (`CMakeLists.txt` + `MinHook` `DllMain` outputting to `pc port/<Game>/out/`). |
| `minhook` | **MinHook** | Optional | x86/x64 API hooking library for non-destructive proxy DLLs and runtime patches. |
| `dxvk` | **DXVK** | Optional | Direct3D 9-to-Vulkan translation DLLs for per-game GPU compatibility. |
| `quickbms` | **QuickBMS** | Optional | Scriptable archive extractor for `.pak`, `.dat`, `.wad`, `.wrs` containers. |


## Modding / Misc (`misc`) — Optional Direct-Download Utilities

| Tool ID | Name | Status | Purpose & When to Use |
| :--- | :--- | :--- | :--- |
| `blender-mcp` | **MCP for Blender (AI Bridge)** | Optional | `ahujasid/mcp-for-blender` bridge installed via `uv` (`mcp-for-blender`) letting AI agents connect to your existing Blender workflow to inspect scenes, edit meshes, and run scripts. |
| `x64dbg` | **x64dbg / x32dbg** | Optional | Live Win32/x64 runtime debugger (`x32dbg.exe`, `x64dbg.exe`, `x96dbg.exe`) for inspecting registers, detours, and process memory. |
| `sevenzip` | **7-Zip (Archive CLI)** | Optional | Standalone `7zr.exe` CLI for inspecting and packing large game containers and mod archives. |
| `imhex` | **ImHex (Pattern Hex Editor)** | Optional | Portable hex editor with Pattern Language (`imhex.exe`, `imhex-gui.exe`, `--pl`) for decoding binary asset formats. |
