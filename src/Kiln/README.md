<div align="center">
  <img src="../Assets/kiln-logo.png" alt="Kiln Logo" width="128" />
  <h1>Kiln</h1>
  <p>Desktop semantic decompilation, native Windows PC port orchestration, mod authoring, and release publishing workbench.</p>
</div>

---

**Kiln** (`src/Kiln/`, compiled to `Kiln.exe`) is the Windows host studio of the **Golem & Kiln** ecosystem.

## Responsibilities
- **Semantic C99 Decompilation (`semantic/<Game>/`)**: Multi-platform workspace tracking across N64, PS1, PS2, and Win32 targets grounded against read-only truth oracles (`recomp/`), with automated `semantic_verify.py` Polish/Clang gates.
- **Native PC Ports & Mods (`pc port/<Game>/`)**: Orchestrates recompilation, HAL adapters, smoke testing, and siloed `mods/<mod>/` A→Z bundles.
- **Toolchain & Reference Management (`toolchain/`, `reference_library/`)**: Installs/verifies Ghidra, LLVM-MinGW, N64Recomp, PsyCross, PS2Recomp, and CMake/Ninja, and browses clean upstream reference projects.
- **Unified Publishing (`Published/<game>/`)**: Stages clean-room semantic decomp (`kiln_decomp/`) + clean-room PC port source & mods (`golem_pc_port/`) together under one Git-tracked workspace and tracks published GitHub status on Home cards and Game Detail headers.
- **Handheld Sync & Release Host (`Golem.Sync`)**: Serves verified PC port releases, artwork, metadata, and two-way memcard save sync to **Golem** over LAN/wired link.

## Build & Run
```bash
dotnet build src/Kiln/Kiln.csproj
dotnet run --project src/Kiln/Kiln.csproj
```
