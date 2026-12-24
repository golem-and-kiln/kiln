# 000 — Universal Dewey-Decimal Game Knowledge Codex & New-Game Adoption Blueprint

> **Canonical Location:** `R:\AI Coding\Decompilation\PC Games\codex\`
> **Purpose:** Eliminate LLM context compaction and repetitive raw-codebase re-reading forever by archiving era, scripting-VM, engine, retail-game, and mod knowledge into a permanent, integer-numbered library paired with a `< 30ms` SQLite/FTS5 query CLI (`codex_query.py`).

---

## 1. The Zero-Base Dewey-Decimal Shelf Classification (`000`–`600`)

Every fact discovered while decompiling, reverse-engineering, scripting, or modding a game belongs on **exactly one shelf** determined by its **scope of reuse**:

| Call Number | Shelf Folder | Reusability Scope | What Lives Here |
| :--- | :--- | :--- | :--- |
| **`000`** | `000_catalog/` | **Universal Meta-System & Master Library DB** | Master taxonomy, `codex_library.db` (cross-game SQLite + FTS5 + faceted tags + SHA-256 drift tracking), `profiles/<game>.json` manifests, and master shelf registry. |
| **`100`** | `100_era_foundations/` | **Hardware / OS / Compiler Era** | Cross-engine engineering realities of a decade/platform (`110` 1995–2000 PS1/Win9x fixed-point; `120` 2001–2006 WinXP x86 / MSVC 6–7.1 / Direct3D 8–9 / DirectInput 8 / FPU / ZIP-PAK; `130` 2007–2014 DX9c–DX11 multicore). |
| **`200`** | `200_scripting_vms/` | **Embedded Language / Bytecode VM** | Complete grammar, truthiness, scoping/upvalue rules, C/C++ stack marshalling, and era-authentic idioms for embedded game scripting VMs (`210` **Lua 4.0**, `220` **Acknex WDL / Lua 5.x / QuakeC / Squirrel**). Any future Lua 4.0 game immediately inherits `210`! |
| **`300`** | `300_engines/` | **Engine Family & Middleware** | Subsystem lifecycles, frame tick order, C++ $\leftrightarrow$ VM API Bibles, entity/physics/AI contracts, and binary `.sav` / archive stream specs (`310` **CryEngine 1**, `320` **Argon Engine** incl. `323_ARGON51_CHERNOBYL_UNDERGROUND_DECOMP_SPEC.md`, `330` **Conitec Acknex A6**). |
| **`400`** | `400_game_indexes/` | **Specific Retail Game (Vanilla Ground Truth + Books)** | Per-game `<game>_codex.db` (U0–U2 mechanical + 4-bucket index), `books/4XX_BOOK_*.md` (100% pure, community-shareable Vanilla Spine Books & Family Compendiums), and `419_PINNED_BOOK_HASHES.json` cryptographic freshness manifests. |
| **`500`** | `<Workspace>/utilities/codex/` | **Specific Active Mod (Delta Literature)** | Stored inside each active playable mod workspace (`500_FAR_CRY_JANK_MOD_LEDGER.md`, `510_BOOK_INVENTORY_PHONE_BANDAGE.md`): custom gameplay invariants, Spine Books for mod "God" files, and forensic bug postmortems. |
| **`600`** | `utilities/scripts/codex/` + `codex/backups/` | **Reusable Query, Compiler & Rolling Backups** | `codex_builder.py`, `codex_understand.py`, `codex_query.py` (`--book`, `--tag`, `--understand`, `--spine`, `--check-drift`), `cry_sav_inspector.py`, `lint_lua40.py`, and rolling timestamped `.zip` snapshots in `codex/backups/`. |

---

## 2. Why LLMs Used to Compact — And How the Codex Stops It Cold

### The Old Failure Mode ("Sisyphus Paging")
1. User reports a bug (e.g., *"checkpoint save right before dying broke my save"* or *"AI T-poses"* or *"Lua outer variable error"*).
2. Agent runs 15–40 `grep` + `read_file` calls across 4,000-line `.cpp` files, `.pak` archives, and 800 KB `mission_*.xml` files just to locate method signatures, execution order, and entity bindings.
3. Context window hits ~150k tokens and **compacts**, destroying 95% of those raw file reads.
4. Next session, the agent has to read the **exact same 4,000-line files again** for the next feature!

### The New Codex Workflow ("Index Once, Query in 20ms, Harvest Forever")
1. **Check Shelf `200` + `300` + `500` Tomes First (`1` read, ~150 lines)**: Read the focused subsystem spec (e.g. `313_CRYENGINE1_SAVE_STREAM_AND_CHECKPOINT_SPEC.md` or `210_LUA40_COMPLETE_LANGUAGE_SPEC.md`).
2. **Run `codex_query.py` (`< 30ms`, `<= 40` output lines)**: Jump straight to the exact `file:start_line-end_line` for any C++ symbol, C++$\rightarrow$Lua API binding, PAK script, CVar, or placed level entity.
3. **Bounded Surgical `read_file` (`<= 120` lines)**: Open *only* the exact lines you are about to edit.
4. **Mandatory Harvest Step**: If you had to read unindexed engine code or reverse-engineer a binary format (like `.sav` Huffman streams), **promote that specification into Shelf `200`/`300`/`400`/`500` and promote any scratch parser into `600`** before finishing the task!

---

## 3. Repeatable Blueprint: Onboarding EVERY Future Game (`Game #2 .. #N`)

Whenever you start modding or decompiling **any new game** in `R:\AI Coding\`, follow this exact 5-step intake checklist (takes **< 10 minutes** on Day 1 and saves **dozens of compactions** across the life of the project):

1. **Identify Its Inherited Shelves (`100` + `200` + `300`)**:
   - Check which Era shelf (`110`/`120`/`130`), Scripting VM shelf (`210` Lua 4.0, `220` Lua 5.x / WDL / etc.), and Engine shelf (`310` CryEngine 1, `320` Argon, `330` Acknex, or create `340_<new_engine>/`) apply. Everything already on those shelves transfers for **free**!
2. **Create `codex/000_catalog/profiles/<game_slug>.json`**:
   - Point `cpp_roots` (SDK/source if any), `decomp_silo_root` (`training_data/games/<Game Title>` if binary-decompiled via Ghidra/Macro!), `script_paks` / `script_loose_roots`, and `level_roots` at the game's files.
3. **Run `codex_builder.py --game <game_slug>`**:
   - Automatically builds `codex/400_game_indexes/<4XX_game>/<game_slug>_codex.db` (SQLite + FTS5) + Markdown master catalogs in seconds.
4. **Create `<Game Workspace>/utilities/codex/500_<GAME>_MOD_LEDGER.md` & Link in Workspace `AGENTS.md`**:
   - Add a mandatory rule in the game's `AGENTS.md` instructing agents to activate `game-codex` and run `codex_query.py` before opening raw engine/PAK files.
5. **Grow the Shared Library on Every Discovery**:
   - Language quirk? $\rightarrow$ File in `200_scripting_vms/`.
   - Engine lifecycle / format / API rule? $\rightarrow$ File in `300_engines/`.
   - Vanilla level/entity ground truth? $\rightarrow$ File in `400_game_indexes/`.
   - Mod-specific invariant or bug postmortem? $\rightarrow$ File in `500_<GAME>_MOD_LEDGER.md`.
