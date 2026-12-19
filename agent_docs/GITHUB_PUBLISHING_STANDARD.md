# GitHub Publishing Standard (`golem-and-kiln` Game Monorepos)

> **Purpose:** Canonical packaging, metadata, licensing, `README.md`, and clean-room push standard for every game repository published under `https://github.com/golem-and-kiln` (aligned with `PS2-echo-night-beyond`, `PS2-evergrace`, `PS2-michigan-report-from-hell`, `N64-007-the-world-is-not-enough`, and `.github/profile/README.md`).

Never push a raw `pc port/<Game>/` workspace directly as the root of a game repository. Instead, stage a unified **clean-room monorepo** outside the live workspace and push that clean tree.

---

## 1. Unified Repository Root Layout & Naming Standard

> **Repository Naming Standard (Mandatory Going Forward):** Every game repository name under `golem-and-kiln` (and its local `Shared\Published\<repo-name>\` folder) MUST follow `<CONSOLE>-<lowercase-hyphenated-readme-title>` — uppercase console shorthand (`N64`, `PS1`, `PS2`, `DC`, `GC`, `PC`, etc.) followed by the lowercase hyphenated game title from the README `<h1>` (e.g., `N64-007-the-world-is-not-enough`, `PS2-evergrace`, `PS1-silent-hill`, `PC-kabus-22`).
>
> **Folder Naming Law (Mandatory Going Forward):** All folders inside published repositories and any new project directories MUST use lowercase `snake_case` with no spaces or Title Case (e.g., `kiln_decomp/`, `golem_pc_port/`).

Every completed game repository under `golem-and-kiln` contains **exactly** these top-level entries at the root:

```text
<repo-root>/
├── .github/
│   ├── badges/            # 2x2 SVG status badges (decomp, pc-port, playable, finished)
│   └── cover.jpg          # Official custom 2:3 cover (Miniatures Art Style, no trademarked logos)
├── .gitignore
├── LICENSE                # Exact GNU General Public License v3.0 (from Kiln root LICENSE)
├── README.md              # Canonical centered header, 2x2 SVG badges, important notice, subsystem table & legal notice
├── golem_catalog.json     # Golem launcher catalog metadata (schemaVersion: 1)
├── kiln_decomp/           # Clean-room semantic C99 decompilation (exported via Kiln)
└── golem_pc_port/         # Clean-room native x64 PC port source & CMake build tree
```

### Root `.gitignore` Template

```gitignore
# Local Kiln / Golem workspace link
.golem-published.json

# Retail ROMs, disc images, and build artifacts (never commit)
*.z64
*.v64
*.n64
*.iso
*.bin
*.cue
*.chd
*.rom
*.elf
*.exe
*.dll
*.pdb
*.obj
*.o
*.a
*.lib
*.pyc
build/
out/
dist/
recomp/
recomp_src/
userdata/
roms/
asm/
dataset/
baserom/
```

> **Note:** Inside `golem_pc_port/.gitignore`, explicitly allowlist non-copyrighted pipeline seeds when present (e.g., `!port/gs/pc/pipeline_seed.bin`).

---

## 2. `golem_catalog.json` Schema & Metadata Rules

Place `golem_catalog.json` at the repo root (`UTF-8`, no BOM):

```json
{
  "schemaVersion": 1,
  "gameId": "<platform>-<game-key>",
  "gameKey": "<slug>",
  "displayTitle": "<Display Title>",
  "platform": "<n64|ps1|ps2|pc>",
  "platformLabel": "<Nintendo 64|PlayStation|PlayStation 2|Windows PC>",
  "releaseDate": "YYYY-MM-DD",
  "releaseYear": "YYYY",
  "developer": "<Developer>",
  "publisher": "<Publisher>",
  "genre": "<Genre>",
  "summary": "<Concise factual summary>",
  "libretroSystem": "<Sony_-_PlayStation_2|Nintendo_-_Nintendo_64|Sony_-_PlayStation>",
  "libretroName": "<No-Intro / Redump exact database title>",
  "coverUrl": "https://raw.githubusercontent.com/Golem-and-Kiln/<RepoName>/main/.github/cover.jpg",
  "isPlayable": true,
  "isFinished": false,
  "pcSourceFormat": "both"
}
```

> **Note:** `pcSourceFormat` (`"iso"` | `"folder"` | `"both"`) is optional and used **only for native PC games** — see [PC_GAME_SOURCE_FORMATS.md](PC_GAME_SOURCE_FORMATS.md). `isPlayable`/`isFinished` mirror GitHub topics (`golem-playable` = Beta channel; `golem-finished` + `golem-playable` = Stable channel for everyone).

### GitHub Repository Metadata

- **Description:** `<Display Title> (<PlatformTag>) — Kiln Decomp & Golem PC Port` (e.g., `Shadow Tower Abyss (PS2) — Kiln Decomp & Golem PC Port`)
- **License:** **GNU GPL v3.0** (`GPL-3.0`) matching `R:\Golem and Kiln\Kiln\LICENSE` (GitHub detects `GPL-3.0` automatically from the exact GPLv3 `LICENSE` text).

---

## 3. Canonical `README.md` Template

> Full step-by-step replicable recipe (cover, badges, `scale head` prompt, `generate_spice_scale.py`, quote block, and verification) lives in the Kiln blueprint: [`blueprints/github-readme.md`](../blueprints/github-readme.md).

Match the exact centered HTML header, SVG badge order, attribution, Golem CTA, subsystem breakdown table, and legal notice used across `enbps2`, `evergraceps2`, and `mrfhps2`:

```markdown
<table align="center">
  <tr>
    <td align="center" valign="middle">
      <img src=".github/cover.jpg" alt="<Game Title> (<PlatformTag>)" width="240" />
    </td>
    <td align="center" valign="middle">
      <p>
        <img src=".github/badges/badge-decomp.svg" alt="Decomp Status" />
        <img src=".github/badges/badge-pc-port.svg" alt="PC Port Status" />
        <br />
        <img src=".github/badges/badge-playable.svg" alt="Playable" />
        <img src=".github/badges/badge-finished.svg" alt="Finished" />
      </p>
      <p>Vibe coded by <a href="https://github.com/sheeshfr"><b>SheeshFr</b></a></p>
      <p><a href="https://github.com/Golem-and-Kiln/golem"><img src="https://raw.githubusercontent.com/Golem-and-Kiln/golem/main/src/Assets/golem-logo.png" alt="Golem Logo" width="80" /></a></p>
      <p><a href="https://github.com/Golem-and-Kiln/golem"><b>Play it on Golem</b></a></p>
    </td>
  </tr>
</table>

<p align="center"><img src=".github/badges/spice-scale.svg" alt="Mostly QoL" width="680" /></p>

> *(Short, voice-faithful author quote block explaining how this PC port differs from the vanilla game — bullet points for lists, blending casual notes with technical specifics. Use the `> [!IMPORTANT]` "Not a Vanilla Recomp" block only as a placeholder before the scale and quote are written.)*
>
> -[SheeshFr](https://github.com/sheeshfr)

---

## Kiln Decomp Progress

- <N_FILES> files totaling <N_LINES> lines of code
- <N_FUNCS> functions with <N_SYMBOLS> symbols named
- <N_STRUCTS> structs, <N_FIELDS> fields, <N_GLOBALS> globals

| Folder | Files | Purpose |
|---|---:|---|
| [`kiln_decomp/src/game/<subsystem>/`](kiln_decomp/src/game/<subsystem>/) | <N> | <Plain-English subsystem summary> |

## Legal & Clean-Room Notice

This repository contains **no copyrighted game assets, retail ROMs/ISOs, retail binaries, raw disassembly, static recompilation output, or console SDK files**. Supply your own lawfully dumped copy locally to build or play.
```

Rules for `README.md`:
- List only non-empty `kiln_decomp/src/game/<subsystem>/` directories in the table.
- Derive every file count, line count, function/symbol count, and struct/field/global count directly from the exported `kiln_decomp/docs/GUIDE.md` and `kiln_decomp/docs/progress/summary.json`.
- Maintain the 2×2 `.github/badges/` SVG badges via `Kiln\tools\update_published_badges.ps1` (or `PublishedWorkspaceService`) and use clean UTF-8 without BOM or mojibake.
- **Mod Spice Scale (`scale head`) & Author Quote Block Standard (Finished / authored repos):** Replace the generic `> [!IMPORTANT]` block with `.github/badges/spice-scale.svg` up top (generated by `Kiln\tools\generate_spice_scale.py --level <1..5> --head <scale_head_img> --out .github/badges/spice-scale.svg`). Everything is blueprinted except the game's **scale head** (a floating Miniatures Art Style character head or iconic item on pure white, automatically keyed to transparent and placed raw above the active notch dot with NO circle/ring). Show only the centered rating header (`Mostly QoL`, `Light Mods`, `Moderate Mods`, `Heavy Mods`, `Total Conversion`) — no `"Mod Spice Scale"` text, no `"X/5"`, and no capsule. Directly underneath, place a Markdown quote block (`>`) repackaging the user's casual spill in their voice with technical specifics and bullet points, always ending with `> -[SheeshFr](https://github.com/sheeshfr)` (no `Author's Note` badge/header).
- **Org Profile README Showcase (Finished games):** Marking a game **Finished** prepends its `.github/cover.jpg` link to the front of the centered **Finished PC Ports** grid (rows of **4**, new `<p>` row once 4 is surpassed) inside `Golem-and-Kiln/.github/profile/README.md` (`<!-- FINISHED_GAMES_START -->` / `<!-- FINISHED_GAMES_END -->`), automated by `Kiln\tools\update_org_finished_showcase.ps1` and called by `publish_game_release.ps1 -MarkFinished`.

---

## 4. `kiln_decomp/` Folder Rules

1. Generate a clean-room decomp export first via `Kiln.exe --export-decomp "<Game>"` into `exports/<game>-decomp/`.
2. Copy **only** these 5 sanitized directories into `<staging>/kiln_decomp/`:
   - `bridge/`
   - `config/`
   - `docs/` (must include `GUIDE.md` and `progress/badge-progress.svg`, `badge-named.svg`, `badge-structs.svg`)
   - `include/`
   - `src/` (remove any empty placeholder subsystem directories so every folder matches `README.md`)
3. **Omit** `build/`, `asm/`, `recomp/`, and duplicate `.gitignore` / `LICENSE` / `README.md` inside `kiln_decomp/`.

---

## 5. `golem_pc_port/` Folder Rules

Copy only clean port source & build files from `pc port/<Game>/` into `<staging>/golem_pc_port/`:

- **Include:**
  - `.gitignore` (matching the canonical `golem_pc_port/.gitignore` template with `out/`, `work/`, `data/`, `userdata/`, `decomp/` ignored)
  - `CMakeLists.txt`, `CMakePresets.json`, `port_version.json`
  - `cmake/`, `game/`, `port/`, `tests/`, `tools/`
  - `mods/` (only if populated; omit empty directory or keep `.gitkeep` only when mods exist)
  - `third_party/` containing `cjson/`, `ico-audio/`, `imgui/`, `libchdr/` (strip any nested `.git/` directory!) plus `third_party/README.md` pointing builders to upstream dependencies instead of vendoring multi-megabyte external repos:
    ```markdown
    # Third-Party Dependencies

    Clone `Arntzen-Software/parallel-gs` into `third_party/parallel-gs/` before building.
    ```
- **Strictly Omit:**
  - `out/`, `build/`, `userdata/`, `work/`, `data/`
  - `decomp/` (already shipped cleanly at `kiln_decomp/`)
  - `patches/` (if only template placeholders), donor-game `docs/`, `CLAUDE.md`, donor `README.md` / MIT `LICENSE`
  - `third_party/parallel-gs/` (or other large external upstream git submodules) and any nested `.git/` directories
  - Any retail media (`.iso`, `.chd`, `.bin`, `.cue`, `.z64`, `.v64`, `.n64`, `.elf`, `.irx`) or compiled binaries (`.exe`, `.dll`, `.pdb`, `.a`, `.o`)

---

## 6. Clean Staging (`Shared\Published\`) & Verification Workflow

Kiln displays the GitHub badge on game cards by scanning `R:\Golem and Kiln\Shared\Published\<repoName>\` (`PublishedWorkspaceService.ScanPublishedRepos()`). **Never stage into a throwaway scratch folder alone** — always stage and maintain the canonical local checkout inside **`R:\Golem and Kiln\Shared\Published\<repoName>\`**:

1. **Stage directly in `R:\Golem and Kiln\Shared\Published\<repoName>\`** (outside `pc port/<Game>/` so the local Kiln development checkout stays clean without disturbing its build tree).
2. **Pre-commit audit:** Verify:
   - Exact tracked root entries (`.github/badges/`, `.gitignore`, `LICENSE`, `README.md`, `golem_catalog.json`, `kiln_decomp/`, `golem_pc_port/`).
   - Zero nested `.git` folders anywhere inside `kiln_decomp/` or `golem_pc_port/`.
   - Zero files `> 10 MB`, zero `out/` / `userdata/` / `parallel-gs/` / retail media files.
   - `LICENSE` matches GNU GPL v3.0 (`Kiln\LICENSE`).
3. **Write `.golem-published.json`** (UTF-8 without BOM; automatically gitignored by root `.gitignore`) at `R:\Golem and Kiln\Shared\Published\<repoName>\.golem-published.json` so Kiln immediately attaches the published repo & shows the GitHub Octocat badge in the top-right corner of the game card:
   ```json
   {
     "gameKey": "<game-slug>",
     "rawTitle": "<KilnProjectTitle>",
     "displayTitle": "<Display Title>",
     "platform": "<n64|ps1|ps2|pc>",
     "repoName": "<repoName>",
     "repoUrl": "https://github.com/Golem-and-Kiln/<repoName>",
     "isFork": false,
     "isPlayable": false,
     "upstreamUrl": null,
     "lastSyncedUtc": "<YYYY-MM-DDTHH:MM:SSZ>"
   }
   ```
4. **Commit & Push Safely:**
   - Initialize `git` on `main`, confirm `.golem-published.json` is ignored (`git status --short`), commit, read `GH_TOKEN` / `GITHUB_TOKEN` strictly in memory, and push via `-c "http.https://github.com/.extraheader=AUTHORIZATION: basic <base64>"` (never storing tokens in `.git/config` or printing them).
   - Update repository `description` via GitHub REST API `PATCH /repos/golem-and-kiln/<repo>`.
5. **Post-Push Remote & Kiln UI Verification:**
   - Check `GET /repos/golem-and-kiln/<repo>` (`license.spdx_id == "GPL-3.0"`, matching `description`).
   - Check `GET /repos/golem-and-kiln/<repo>/contents` confirms the exact `snake_case` root entries.
   - Check `golem_pc_port/third_party` excludes `parallel-gs` and lists `README.md`.
   - Run `"R:\Golem and Kiln\Kiln\Kiln.exe" --platform <platform> --view decomps --render-png <out.png>` (and `--status-json`) and visually inspect `<out.png>` to confirm the **GitHub Octocat badge** renders in the top-right corner of the card in Kiln.
