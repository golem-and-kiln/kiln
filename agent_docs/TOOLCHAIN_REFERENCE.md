# Toolchain Reference (`toolchain/`)

Always read `golem_context.json` → `toolchain[]` for the exact resolved `path` and `status` (`Installed`, `BundledReady`, `DetectedExternal`, `NotInstalled`) on the user's machine.

- Managed downloads live in `toolchain/<scope>/<id>/`
- Built-in Golem scripts live in `toolchain/bundled/<id>/`
- External user-linked tools are stored in `golem_toolchain_links.json`
- **On-Demand Installation (`download_tools_as_needed`):** By default (`true`), users do not have to pre-download tools before starting a task. If a required toolchain tool is `NotInstalled`, run `Kiln.exe --ensure-toolchain <n64|ps1|ps2|pc|shared|all>` (or `Kiln.exe --install-tool <id>`) so Kiln downloads, installs, and dependency-sorts them via its multi-stream downloader before proceeding.

## Baseline (`shared`) — Required Core & Cross-Platform Optionals

| Tool ID | Name | Status | Purpose & When to Use |
| :--- | :--- | :--- | :--- |
| `llvm-mingw` | **LLVM-MinGW (Clang C99/C++)** | Required | Host compiler (`clang.exe`, `clang++.exe`, `lld`). Compiles `decomp/src/` C99 units with `-Wall -Wextra -Werror`, builds `recomp/` Truth Oracles, and compiles native PC ports. |
| `cmake` | **CMake** | Required | Generates Ninja/Make build files for `recomp/`, `RT64`, `PsyCross`, `PS2Recomp`, and native `pc port/` builds. |
| `ninja` | **Ninja** | Required | Fast parallel build runner invoked by CMake (`cmake -G Ninja`). |
| `uv` | **uv** | Required | Fast portable Python 3.12 runtime and package manager (`uv.exe`). Runs Python RE scripts without relying on global system Python. |
| `python-re` | **Python RE Packages** | Required | `capstone`, `keystone-engine`, `pefile`, `pyelftools`, `pycparser`, `psutil`, `toml`, `colorama`, `pyyaml` used by intake, ELF/PE inspection, and bridge scripts. |
| `golem-semantic-scripts` | **Golem Semantic Suite** *(Bundled)* | Required | Built-in scripts (`semantic_verify.py`, `semantic_bridge_gen.py`, `fnpack.py`, `namepack.py`) for generating ABI bridges, differential verification, and function/symbol packs. |
| `sdl2` | **SDL2 Dev Libraries** | Optional | Cross-platform windowing, input, and audio headers/libs for native PC ports across N64, PS1, PS2, and PC. |
| `git` | **MinGit** | Optional | Portable Git CLI (`git.exe`) when system Git isn't available for cloning submodules or clean-room `exports/`. |
| `m2c` | **m2c (`m2c.py`)** | Optional (auto on consoles) | Translates MIPS (`R3000A`, `VR4300`, `EE R5900`) assembly functions into initial C drafts on N64/PS1/PS2. |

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
