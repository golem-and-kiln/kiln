# FOR AGENTS — Kiln Workspace Table of Contents

> **How to use this file:** Treat this as a **router**, not a manual to keep loaded in full. Read **`golem_context.json`** first, obey the 5 Golden Rules below, and open **only** the `agent_docs/` guide relevant to your current task.

## Golden Rules

1. **Read `golem_context.json` first** (or run `"<WorkspaceRoot>\Kiln.exe" --status-json`) for exact paths (`roms_root`, `semantic_root`, `pc_port_root`, `reference_library_root`, `blueprints_root`, `blueprints[]`, `reference_library[]`, `toolchain[]`, `download_tools_as_needed`, `projects[]`, `community_ports[]`, `mods[]`, and `projects[].bug_reports[]` — inspect unpacked files directly under `unpacked_dir`). When `download_tools_as_needed` is `true` and required toolchain tools are missing, run `"<WorkspaceRoot>\Kiln.exe" --ensure-toolchain <platform>` before starting.
2. **Retail ROMs & Reference Library are strictly read-only.** Never write, rename, or delete anything in `roms/`, external `rom_source_folders`, `reference_library/`, or linked `reference_library[]` folders. Never copy foreign game templates (`include/kf4/`, `kf4_*`) into clean exports.
3. **Keep work in its designated staging zone & finish decomp first:**
   - Reverse engineering, static recompilation, C99 lifting, and verification → **`semantic/<RomName>/`** (complete Stage 03 Clean C & Stage 04 Oracle Verify before starting a homemade PC port)
   - Native Windows HAL, rendering/audio/input/save hooks, and builds → **`pc port/<RomName>/`** (single unified `<Port>.exe` with clean base `port/` + siloed `mods/<folder>/` `A → Z` override house + `F1 → Mods` reload warning per `agent_docs/PC_PORT_WORKFLOW.md`; as the final step right after the vanilla 30-second smoke test passes, apply and re-verify **every** `blueprints/` file tagged `genre: Prerequisite` matching `all` or that game's platform — including **Mouse Menus** (`blueprints/universal-menu-mouse-ux.md`) and **Golem Overlay** (`blueprints/golem-f1-overlay.md`), plus for every N64 game **N64 Controller & Rumble Combo Pak** (`blueprints/n64-controller-rumble-pak.md`); `PC`-only prerequisites (`100% Portable PC Game`) are kicked off manually)
   - Modding & community port isolation → **`Vanilla/` (`READ-ONLY`) + `Modded/` + `workshop/`**
4. **Never ship retail media.** Bundles in `pc port/<RomName>/releases/` or mod exports must never include `.z64`, `.v64`, `.n64`, `.iso`, `.chd`, `.bin`, `.cue`, or `.img`.
5. **Follow zero-cheat semantic C99 standards & `agent_notes`:** Enforce the workspace rules in `AGENTS.md` (two-phase Struct Skeleton → Bottom-Up lifting, descriptive subsystem folders, oracle-grounded symbols, evidence-backed constants, living mod-backport, and `semantic_verify.py --strict` / `--require-polish` gates documented in `agent_docs/SEMANTIC_WORKFLOW.md`).
6. **Use lowercase `snake_case` for folders going forward:** All new folders created across the project and all published repository folders MUST use lowercase `snake_case` with no spaces or Title Case (e.g., `kiln_decomp/`, `golem_pc_port/`).

---

## Directory Map

```text
Kiln/
├── FOR_AGENTS.md                  <-- Lean Table of Contents (you are here)
├── agent_docs/                    <-- Load on demand per task (see table below)
│   └── extras/                    <-- Deep-dive platform playbooks & GDDS codexes
├── golem_workspace.json           <-- Connected ROMs, community ports, mods & links
├── golem_context.json             <-- Live JSON state (auto-synced by Kiln)
├── golem_toolchain_links.json     <-- Linked external 3rd-party tools
├── roms/                          <-- Read-only retail N64/PS1/PS2 media
├── semantic/<RomName>/            <-- Decompilation & Truth Oracle staging zone
├── pc port/<RomName>/             <-- Native Windows PC port staging zone
├── blueprints/                    <-- Reusable recomp & PC port templates (N64 FPS, Menu UX, etc.)
├── reference_library/             <-- Read-only upstream decomps & PC ports for AI lookup
├── toolchain/                     <-- Managed & bundled tools (shared, pc, n64, ps1, ps2, misc, bundled)
└── vault/                         <-- Local user-collected DB (never commit/share; see vault/legal_warning.txt)
```

---

## Topic Guides (`agent_docs/`)

Open **only** the guide that matches what you are doing right now:

| When your task involves... | Read this guide |
| :--- | :--- |
| Bootstrapping a ROM, Truth Oracle (`recomp/`), symbols, structs, clean C99 (`decomp/`), shadow verification, or `summary.json` | [agent_docs/SEMANTIC_WORKFLOW.md](agent_docs/SEMANTIC_WORKFLOW.md) |
| Wiring native graphics/audio/input/saves, building Windows `.exe`s, F12 bug reports, or universal PC port standards | [agent_docs/PC_PORT_WORKFLOW.md](agent_docs/PC_PORT_WORKFLOW.md) |
| Applying a reusable genre/system recomp boilerplate (e.g. Modern Movement for 1st & 3rd person MKB + Twin-Stick, Universal Menu Mouse UX) | [blueprints/](blueprints/) |
| Modding PC games, Official Mod SDK community ports (`mod_contract.json`), Bare-Bones Recomp forks, `tunables.json`, or proxy DLLs | [agent_docs/MODDING_WORKFLOW.md](agent_docs/MODDING_WORKFLOW.md) |
| Looking up or logging cross-project hardware quirks, microcodes (`F3DJFG`/`RT64`), or `N64Recomp` / PS2 renderer traps (**GDDS**) | [agent_docs/GDDS.md](agent_docs/GDDS.md) |
| Finding which compiler, recompiler, splitter, renderer, or bundled script to invoke across scopes (`shared`/`pc`/`n64`/`ps1`/`ps2`/`misc`) | [agent_docs/TOOLCHAIN_REFERENCE.md](agent_docs/TOOLCHAIN_REFERENCE.md) |
| Packaging, licensing, writing `README.md`/`golem_catalog.json`, or pushing unified `kiln_decomp/` + `golem_pc_port/` repos to GitHub | [agent_docs/GITHUB_PUBLISHING_STANDARD.md](agent_docs/GITHUB_PUBLISHING_STANDARD.md) |
| Querying/updating Kiln via CLI (`--status-json`, `--ensure-toolchain`, `--mod-*`, `--render-png`) or reading `golem_context.json` | [agent_docs/CLI_AND_SYNC.md](agent_docs/CLI_AND_SYNC.md) |
| Optional deep-dive codexes (`n64/` GDDS books, PS2 playbook §6 renderer/IOP safeguards, PS1 & PC engine codexes) | [agent_docs/extras/](agent_docs/extras/) |
