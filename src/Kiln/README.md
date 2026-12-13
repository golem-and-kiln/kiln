<div align="center">
  <img src="../Assets/golem-build-logo.png" alt="Golem Build Logo" width="128" />
  <h1>Golem Build</h1>
  <p>Desktop semantic decompilation, native Windows PC port orchestration, mod authoring, and release publishing workbench.</p>
</div>

---

**Golem Build** (`src/Golem.Build/`, compiled to `Golem.exe`) is the Windows host studio of the Golem ecosystem.

## Responsibilities
- **Semantic C99 Decompilation (`semantic/<Game>/`)**: Multi-platform workspace tracking across N64, PS1, PS2, and Win32 targets grounded against read-only truth oracles (`recomp/`), with automated `semantic_verify.py` Polish/Clang gates.
- **Native PC Ports & Mods (`pc port/<Game>/`)**: Orchestrates recompilation, HAL adapters, smoke testing, and siloed `mods/<mod>/` A→Z bundles.
- **Toolchain & Reference Management (`toolchain/`, `reference_library/`)**: Installs/verifies Ghidra, LLVM-MinGW, N64Recomp, PsyCross, PS2Recomp, and CMake/Ninja, and browses clean upstream reference projects.
- **Unified Publishing (`Published/<game>-golem/`)**: Stages clean-room semantic decomp (`decomp/`) + clean-room PC port source & mods (`pc-port/`) together under one Git-tracked workspace and tracks `Published on GitHub` status on Home cards and Game Detail headers.
- **Handheld Sync & Release Host (`Golem.Sync`)**: Serves verified PC port releases, artwork, metadata, and two-way memcard save sync to **Golem Play** over LAN/reverse-push.

## Build & Run
```bash
dotnet build src/Golem.Build/Golem.Build.csproj
dotnet run --project src/Golem.Build/Golem.Build.csproj
```
