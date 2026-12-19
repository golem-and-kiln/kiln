# Community Port & Modding Workflows (`MODDING_WORKFLOW.md`)

Golem supports three paths to a finished, cleanly exported mod without altering read-only retail media or mixing personal save files into distributed releases. For native PC source formats (`iso` vs. `folder` vs. cross-compatible `both`), see [PC_GAME_SOURCE_FORMATS.md](PC_GAME_SOURCE_FORMATS.md).

---

## 1. The Three Modding Paths

| Path | When to Use | Origin ID | Strategy |
| :--- | :--- | :--- | :--- |
| **Path 1 — 100% Homemade** | No community PC port exists yet | `pc` / `console_port` | Full Stages 0–5 semantic C99 (`semantic/<Game>/`) → native Windows PC port (`pc port/<Game>/`) → graduate to **Mods**. |
| **Path 2 — Official Mod SDK Port** | Community port already provides a mod loader/package spec (e.g. **Holyland** `.hlmod`, **N64Recomp** `.nrm`) | `community_sdk_mod` | Register port once via **`PC Ports` → `+ Community Port`** → click **`+ Mod`** → run **Appraise Port SDK** → stage files strictly under `Modded/<mod_root_in_game>/` → validate & export native package. |
| **Path 3 — Bare-Bones Recomp / Port** | Community recomp/port exists with no formal mod loader (e.g. **Mercenaries-Recompiled**) | `community_recomp_mod` | Register via **`PC Ports` → `+ Community Port`** → click **`+ Mod`** → choose **Source Fork + Targeted RE** (lift only needed functions & rebuild) or **Binary / Proxy Override** (`MinHook` proxy DLL / loose file overrides). |

> **Tip:** Registering a community port once under **`PC Ports`** lets you attach any matching Kiln Decomp or `reference_library/` repo once as a read-only SDK and spawn multiple independent mods from that single port.

---

## 2. Canonical Mod Workspace & Safety Contract

Every mod workspace tracked in **Mods** separates vanilla, live edits, and source assets:

```text
<ModWorkspace>/
├── .golem_mod.json                <-- ModProjectEntry manifest (title, origin, approach, upstream, sdk links)
├── AGENTS.md                      <-- Workspace instructions & CLI hooks
├── Vanilla/                       <-- READ-ONLY untouched baseline; NEVER modify directly
├── Modded/                        <-- Live playable build; runtime outputs, configs & mods only
│   └── User Data/                 <-- Saves, keybinds & logs (excluded via preserve_paths)
└── workshop/                      <-- Source, scripts, docs, contracts & deduplicated checkpoints
    ├── mod_contract.json          <-- (Official Mod SDK) Target mod root, required files & package ext
    ├── tunables.json              <-- Live slider/int/bool/string inspector definitions
    ├── src/                       <-- C++/MinHook proxy sources or recomp fork patches
    ├── tools/                     <-- Packing/conversion scripts
    ├── docs/                      <-- README.md, MOD_NOTES.md, TARGETED_RE_PLAN.md
    └── snapshots/                 <-- Content-addressed deduplicated backup store
```

### Hardlink Safety Rule
- When **`UseHardlinks` is enabled**, files inside `Modded/` may be NTFS hardlinks to `Vanilla/` (`Read-Only`). **Never** edit an existing hardlinked file in place — unlink/delete it first or write to a temporary file and atomically replace it (`Move`).

---

## 3. Official Mod SDK Contract (`workshop/mod_contract.json`)

For `community_sdk_mod` projects, Golem enforces `workshop/mod_contract.json` on **Validate Contract** and **Export Mod**:

```json
{
  "schema_version": 1,
  "port_name": "Holyland",
  "upstream_url": "https://github.com/Voicedrew11/holyland",
  "mod_id": "stamina_rebalance",
  "mod_root_in_game": "mods/stamina_rebalance",
  "package_format": "custom_ext",
  "package_extension": ".hlmod",
  "include_mod_root_folder": true,
  "required_files": ["manifest.json"],
  "allowed_extensions": [],
  "build_command": null,
  "sdk_docs_paths": ["README.md"],
  "notes": "Stage mod deliverables strictly under mod_root_in_game."
}
```

- **`mod_root_in_game`:** Exact relative folder under `Modded/` where mods are loaded. Modified files outside it are flagged as out-of-scope errors so core port binaries stay untouched.
- **`package_format` / `package_extension`:** Supports `"custom_ext"` (`.hlmod`, `.nrm`, etc.) or `"zip"` (`.zip`).
- **One-Click Capture:** Click **Copy 'Appraise Port SDK' Prompt** in the Mod Workbench so an agent inspects the port's docs/source and locks in exact manifest keys, folder roots, and extensions.

---

## 4. Bare-Bones Recomp & PC Proxy Workflows

1. **Targeted RE Rule (Minimum Necessary Work):** Do not decompile an entire bare-bones recomp or PC binary just to build one mod. Locate and inspect only the functions, structs, globals, or detour addresses needed by your feature.
2. **Source Fork (`source_fork`):** Modify or rebuild against the linked `PortSourcePath` (using any attached `ReferenceSdkPath` / `decomp/` strictly as read-only symbol/struct intelligence), copying only final executables/DLLs/assets into `Modded/`.
3. **Binary / Proxy Override (`pc` & `binary_override`):**
   - For native Windows PC games linked via **Connect Game(s)**, Golem snapshots binaries to `semantic/<Game>/intake/` (`intake_manifest.json`).
   - Use [`toolchain/bundled/pc-pipeline-scripts/templates/proxy_mod_starter/`](../toolchain/bundled/pc-pipeline-scripts/templates/proxy_mod_starter/) (`CMakeLists.txt` + `src/mod_main.cpp` with `MinHook`) inside `workshop/src/` or `pc port/<Game>/`, outputting compiled `.dll` / config files cleanly into `Modded/`.

---

## 5. Live Inspector Schema (`workshop/tunables.json`)

Register user-tweakable mod settings in `workshop/tunables.json` so Golem renders sliders, numeric steppers, checkboxes, and text boxes in the **Tunables** tab:

```json
{
  "schema_version": 1,
  "tunables": [
    {
      "id": "player_jump_height",
      "group": "Player",
      "label": "Jump Height",
      "description": "Vertical jump velocity multiplier",
      "type": "number",
      "file": "mods/stamina_rebalance/config.cfg",
      "binding": "key_value",
      "key": "jump_height",
      "min": 1.0,
      "max": 12.0,
      "step": 0.5,
      "default_value": "3.0"
    }
  ]
}
```

- **`type`:** `"number"` | `"int"` | `"bool"` | `"string"`
- **`binding`:** `"key_value"` (`key = value`), `"json_path"` (`a.b.c`), or `"regex"` (`pattern` with capture group 1)
- **`file`:** Relative to `Modded/` (or prefixed with `workshop/` for files in `workshop/`).
