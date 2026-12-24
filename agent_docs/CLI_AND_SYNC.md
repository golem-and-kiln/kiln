# CLI & Live Sync Reference

## Headless CLI Commands

All CLI verbs run without opening a GUI window (and sync `golem_context.json` where applicable):

- **Dump full live context JSON:**
  ```powershell
  .\Kiln.exe --status-json [--out path\to\out.json]
  ```
- **Download & install missing toolchain utilities on demand (sorted into `toolchain/<scope>/<id>/`):**
  ```powershell
  .\Kiln.exe --ensure-toolchain <n64|ps1|ps2|pc|shared|all> [--include-optional] [--force]
  .\Kiln.exe --install-tool <toolId[,toolId2,...]>
  ```
- **Link an external 3rd-party tool into Toolchain:**
  ```powershell
  .\Kiln.exe --link-tool <toolId> "<path>"
  ```
- **Connect an existing custom project folder:**
  ```powershell
  .\Kiln.exe --connect-game "<folder>" [--platform n64|ps1|ps2|pc] [--title "<name>"] [--no-manifest]
  ```
- **Add a watched workspace root:**
  ```powershell
  .\Kiln.exe --add-root "<folder>"
  ```
- **Create a clean-room sanitized decomp export (`exports/<game>-decomp/`):**
  ```powershell
  # Windows
  .\Kiln.exe --export-decomp "<Game>" [--json]
  # Linux
  ./Kiln --export-decomp "<Game>" [--json]
  ```
  *2-pass Stage 5 loop:* run `--export-decomp`, then `semantic_verify.py --repo "<decomp_dir>" --strict --require-polish` (persists `100%` Stage 5 polish and portable `exports/<slug>-decomp`), then re-run `--export-decomp` so the exported git repo carries the updated `100%` `summary.json` and passes the sanitizer audit (`user=0`, `paths=0`).
- **Modding CLI helpers (`Mods` workspaces):**
  ```powershell
  .\Kiln.exe --mod-status "<ModTitle>"
  .\Kiln.exe --mod-snapshot "<ModTitle>" [--name "<CheckpointName>"] [--note "<Notes>"]
  .\Kiln.exe --mod-export "<ModTitle>" [--out path\to\mod.zip]
  ```
- **Headless verification & UI PNG rendering:**
  ```powershell
  .\Kiln.exe --self-test
  .\Kiln.exe --view <viewId> --render-png path\to\out.png
  ```

## Summoning the Live GUI

If Golem is already running, this focuses and switches the active window via named pipe:

```powershell
.\Kiln.exe [--platform <n64|ps1|ps2|pc>] [--game "<Title>"] [--view decomps|pcports|mods|bugreports|toolchain|toolchain:<scope>|reference|observer|pcport|settings|help] [--focus]
```

## `golem_context.json` Top-Level Keys

- `golem_root`, `toolchain_root`, `roms_root`, `semantic_root`, `pc_port_root`, `reference_library_root`, `vault_root`, `for_agents_path`
- `download_tools_as_needed` — whether Golem/agents auto-download missing required toolchain tools on demand (`true` by default)
- `rom_source_folders[]` — user's read-only external ROM source bookmarks
- `watched_roots[]` — watched workspace folders
- `reference_library[]` — read-only vanilla upstream decomps and PC ports
- `toolchain[]` — every managed, bundled, and optional tool (`id`, `scope`, `status`, `path`, `version`, `required`)
- `projects[]` — every connected project (`title`, `platform`, `source`, `is_rom_copied`, `is_disconnected`, `rom_path`, `semantic_dir`, `pc_port_dir`, `decomp_pct`, `port_pct`, `slots`, `steps`, `bug_reports[]`)
- `community_ports[]` — registered community ports/recomps (`id`, `title`, `platform`, `install_path`, `source_repo_path`, `upstream_url`, `port_tier`, `recomp_engine`, `mod_load_directory`, `attached_decomp_path`)
- `mods[]` — connected mod projects (`id`, `title`, `origin`, `mod_approach`, `community_port_id`, `upstream_port_url`, `port_source_path`, `reference_sdk_path`, `mod_contract_path`, `workspace_root`, `vanilla_path`, `modded_path`, `workshop_path`, `changed_files`, `snapshot_count`)
- `agent_notes` — source organization standard and user LLM notes
