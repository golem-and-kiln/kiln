<div align="center">
  <img src="src/Assets/kiln-logo.png" alt="Kiln Logo" width="128" />
  <h1>Kiln</h1>
  <p>A local-first Windows desktop engineering workbench for multi-platform semantic C99 decompilation, native Windows PC ports, mods, and game preservation — the forge behind the <a href="https://github.com/Golem-and-Kiln"><b>Golem &amp; Kiln</b></a> ecosystem.</p>
  <p>Vibe coded by <a href="https://github.com/sheeshfr"><b>SheeshFr</b></a></p>
</div>

---

## Clean Separation: Kiln (Forge) & Golem (Player)

**Kiln** focuses strictly on building clean-room decompilations, native Windows PC ports, and mods, while the standalone **[Golem](https://github.com/Golem-and-Kiln/golem)** frontend handles controller-first playback on SteamOS / Linux handhelds and living-room PCs.

> Both apps share **[`src/Golem.Sync/`](src/Golem.Sync/)** (wire DTOs, LAN/wired discovery, Kestrel HTTP server/client, and handheld storage protocol) and can share an optional sibling `../Shared/` directory when checked out side-by-side under `Golem and Kiln/`.

---

## Features

- **Multi-Platform Semantic Decompilation (`semantic/<Game>/`):** End-to-end workspace tracking and verification across **Nintendo 64**, **PlayStation 1**, **PlayStation 2**, and **Win32 PC** targets, enforcing clean, typed, human-readable C99 grounded against read-only truth oracles (`recomp/`).
- **Native Windows PC Ports & Mods (`pc port/<Game>/`):** Dedicated port orchestration with codebase wiring progress, automated boilerplate/stub auditing, siloed A→Z `mods/` bundles, and 30-second live smoke-testing workflows.
- **Unified Git Publishing (`../Shared/Published/<game>/` or `Published/`):** Stages clean-room semantic decompilation (`kiln_decomp/`) and clean-room PC port source & mods (`golem_pc_port/`) per game and tracks published status across Home cards and Game Detail views.
- **Built-In Toolchain Manager:** One-click download, version checking, and external tool linking for **Ghidra**, **LLVM-MinGW**, **N64Recomp / RT64**, **PsyCross**, **PS2Recomp**, **CMake / Ninja**, and bundled Python analysis pipelines.
- **Agent-First Design:** Live machine-readable state (`golem_context.json`), task-scoped agent documentation (`FOR_AGENTS.md` + `agent_docs/`), CLI automation hooks (`--status-json`, `--export-decomp`, `--focus`), and one-click autonomous mission prompt builders.
- **100% Local-First & Private:** Zero telemetry or tracking. Retail ROMs, disc images, and derived local databases stay strictly on your own hardware.

---

## Repository Structure

- **[`Kiln.sln`](Kiln.sln)**: Solution uniting `Kiln` and `Golem.Sync`.
- **[`src/Kiln/`](src/Kiln/)**: Desktop workbench (**Kiln**, C# / .NET 8 / Avalonia 11.2.4) — UI views, platform providers, toolchain manager, port auditor, clean-room export sanitizer, and `PublishedWorkspaceService`. See [`src/Kiln/README.md`](src/Kiln/README.md).
- **[`src/Golem.Sync/`](src/Golem.Sync/)**: Shared protocol, discovery, HTTP sync, and handheld storage library. See [`src/Golem.Sync/README.md`](src/Golem.Sync/README.md).
- **[`src/Assets/`](src/Assets/)**: Icons and mascots (`kiln-logo.png`, `kiln-icon.png`, `kiln.ico`, `golem-logo.png`, `golem-and-kiln-logo.png`).
- **[`blueprints/`](blueprints/)**: Standardized cross-game blueprints (`golem-f1-overlay.md`, `universal-menu-mouse-ux.md`, `n64-controller-rumble-pak.md`, `modern-movement.md`, `4-quick-slots.md`, `pc-full-portability.md`).
- **[`agent_docs/`](agent_docs/)**: Modular AI workflow guides (`SEMANTIC_WORKFLOW.md`, `PC_PORT_WORKFLOW.md`, `TOOLCHAIN_REFERENCE.md`, `CLI_AND_SYNC.md`) and Dewey-Decimal PS1/PC engine codex references under `extras/`.
- **[`toolchain/bundled/`](toolchain/bundled/)**: Bundled Python semantic verification, intake, and macro-decompilation scripts plus `ps2-chd` C wrapper sources.
- **[`AGENTS.md`](AGENTS.md) & [`FOR_AGENTS.md`](FOR_AGENTS.md)**: Hard workspace boundaries, anti-cheat semantic decompilation rules, and agent routing table.
- **[`vault/legal_warning.txt`](vault/legal_warning.txt)**: Local-only knowledge vault isolation notice.

---

## Building from Source

### Prerequisites
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

### Build & Run Kiln
```bash
dotnet build Kiln.sln -c Release
dotnet run --project src/Kiln/Kiln.csproj
```

For the handheld & living-room launcher (**Golem**), see **[`Golem-and-Kiln/golem`](https://github.com/Golem-and-Kiln/golem)**.

> **Note:** Local working directories (`roms/`, `semantic/`, `pc port/`, `reference_library/`, `Published/`, `exports/`, `vault/`, downloaded `toolchain/` binaries, and `golem_*.json` state files) are intentionally excluded via `.gitignore` and managed locally by Kiln at runtime.

---

## Legal & Clean-Room Notice

No retail ROMs, disc images (`.iso`, `.chd`, `.bin`, `.cue`, `.z64`, `.v64`, `.n64`), copyrighted game assets, executable binaries, or user-derived local `vault/` databases are included in this repository. **Kiln** is a clean-room engineering workbench; users must supply their own lawfully owned game media locally.

---

## License

This project is licensed under the [GNU General Public License v3.0](LICENSE).
