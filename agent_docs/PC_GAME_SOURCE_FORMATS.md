# PC Game Source Formats (`iso` vs. `folder` vs. `both`)

> **Purpose:** Standardizes how Golem and Kiln classify, detect, extract, and mod native Windows PC games when players supply them either as an installed folder (Steam / Epic / GOG / repack) or as an abandonware disc image (`.iso`).

---

## 1. The Three Source Format Types

| `pcSourceFormat` | Typical Origin | User Supplies | Extraction Step |
| :--- | :--- | :--- | :--- |
| **`folder`** | Storefront installs (Steam, Epic, GOG) or loose repacks | Extracted game directory | **None** — already extracted; apply patches/mods directly. |
| **`iso`** | Abandonware / disc-only PC games unavailable on storefronts | Retail `.iso` (or disc image) in the unified drop folder | **Read-only extract** — pull assets cleanly from the `.iso` into the local game directory, then apply patches/mods smartly. |
| **`both`** | Delisted / hybrid PC titles (e.g., owned on Steam by one user, only obtainable as an `.iso` or repack online) | **Either** an `.iso` **or** an extracted game folder in the same PC Games / drop folder | **Conditional** — detect what the user dropped: extract only if given an `.iso`, skip extraction if given a `folder`, then run the **exact same** patch/mod/runtime layer. |

---

## 2. Design Principles

1. **Unified Drop Experience (ROM-Like Vibe, No Console Wrapper):**
   - For `iso` and `both` PC games, players drop their `.iso` **or** extracted game folder into the same PC Games / drop folder — no manual mounting or separate setup steps.
   - Unlike console ports (N64 / PS1 / PS2), PC games are **not** wrapped inside a console player emulator. The PC port/patcher simply detects the input, extracts cleanly when given an `.iso`, and applies patches/fixes directly to produce a runnable native PC game.
2. **Read-Only Source Preservation:**
   - Never modify, delete, or overwrite the user's original `.iso` image or storefront vanilla folder.
   - For `folder` installs, back up overwritten vanilla files cleanly (e.g., `_golem_vanilla_backup/` + `.golem_manifest.json` per `PcGameDeployService`).
   - For `iso` sources, mount/read the `.iso` strictly read-only and extract into a clean working game folder before applying overrides/mods.
3. **Cross-Compatibility First (`both` Recommended for Delisted Titles):**
   - Many older PC games are delisted from Steam/GOG: some players still own the Steam `folder`, while everyone else can only obtain an `.iso` or a repack.
   - Whenever possible, target `pcSourceFormat: "both"` so the extraction step is strictly a thin front-end adapter feeding one shared, format-agnostic patching/modding pipeline.
4. **Clean-Room Releases:**
   - Never commit retail `.iso` files, extracted game assets, or copyrighted binaries to GitHub repositories or release zips.

---

## 3. Metadata Schema (`pcSourceFormat`)

Track the format using the optional `pcSourceFormat` property in both Kiln metadata and repo catalogs (omit or `null` for non-PC console titles):

- **`Kiln\userdata\game_metadata.json`** (`GameMetadataRecord.PcSourceFormat`):
  ```json
  "PcSourceFormat": "both"
  ```
- **`golem_catalog.json`** (`CatalogMetadataManifest.PcSourceFormat`):
  ```json
  "pcSourceFormat": "both"
  ```

Valid values: `"iso"`, `"folder"`, `"both"`.

---

## 4. Detection Flow for Cross-Compatible (`both`) PC Ports

```text
Unified PC Games / Drop Folder
  ├── Found extracted game folder (main .exe / data layout)
  │     └── Skip extraction ──► Apply patches / mods / runtime layer
  └── Found .iso disc image
        └── Read-only extract ──► Apply patches / mods / runtime layer
```

See also:
- [MODDING_WORKFLOW.md](MODDING_WORKFLOW.md)
- [GITHUB_PUBLISHING_STANDARD.md](GITHUB_PUBLISHING_STANDARD.md)
- [Workspace AGENTS.md](../../AGENTS.md)
