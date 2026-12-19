---
id: github-readme
title: GitHub README & Release Page
category: Publishing
platforms: all
genre: Prerequisite
donor_game: 007 The World Is Not Enough
donor_port_rel: ../Shared/Published/N64-007-the-world-is-not-enough
summary: Complete blueprint for replicating Golem & Kiln game repo READMEs — 2:3 Miniatures Art Style cover, 2x2 status badges, Play it on Golem CTA, Mod Spice Scale with raw transparent scale head, -SheeshFr author quote block, decomp progress table, and clean-room notice.
tags: all, readme, github, publishing, cover, spice-scale, scale-head, badges, miniatures, golem
---

# GitHub README & Release Page

Replicate the exact look, layout, art, and voice of our flagship **Finished** repo (`N64-007-the-world-is-not-enough`) across every published Golem & Kiln game repository.

> **Reference Implementation:**
> - Live example: `Shared/Published/N64-007-the-world-is-not-enough/README.md`
> - Scale generator: `tools/generate_spice_scale.py`
> - Badge & release scripts: `tools/update_published_badges.ps1`, `tools/publish_game_release.ps1`
> - Full repo rules: `agent_docs/GITHUB_PUBLISHING_STANDARD.md`

---

## Blueprint Checklist (Do NOT Include)

Before publishing, verify none of these retired elements appear anywhere in the README or graphics:
- **No** `<h3>Kiln Decomp &amp; Golem PC Port</h3>` subtitle under the cover/title.
- **No** `> **Start Here:** ... Explorer's Guide ...` callout.
- **No** `Author's Note` badge/header or `> [!IMPORTANT]` box on Finished/authored repos (replace with the Mod Spice Scale + quote block).
- **No** `"Mod Spice Scale"` text, **no** `"X/5"` text, and **no** capsule/pill around the centered scale header.
- **No** circle, ring, or pointer triangle around the **scale head** — float it raw with a clean transparent background directly above the active notch dot.
- **No** ripped retail box art and **no** trademarked logos (e.g., `007`).

---

## Canonical `README.md` Template

Once `.github/cover.jpg` has been made, use a GitHub-safe centered 2-column `<table>` so the 2×2 badges, `Vibe coded by SheeshFr`, Golem logo, and **`Play it on Golem`** sit cleanly **to the right of the cover** (pre-cover WIP repos can stay stacked under `<h1>`):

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

<p align="center"><img src=".github/badges/spice-scale.svg" alt="<Level Label>" width="680" /></p>

> <Short, voice-faithful intro in SheeshFr's casual voice explaining why this game matters and the overall goal of the port:>
>
> - **<Change / Feature>:** <Casual intent blended with real technical specifics from the port/decomp.>
> - **<Change / Feature>:** <...>
>
> -[SheeshFr](https://github.com/sheeshfr)

<p align="center"><img src=".github/hero.jpg" alt="<Game Title> Banner" width="100%" /></p>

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

> **Note:** On **Playable / WIP** repos that don't have a Mod Spice Scale or author quote block yet, keep the standard `> [!IMPORTANT]` `"Not a Vanilla Recomp"` block only as a temporary placeholder until the game is ready for its scale and quote block.

---

## Step-by-Step Recipe

### 1. Official 2:3 Custom Cover (`.github/cover.jpg`)
1. Generate a **2:3 vertical portrait** cover using the **Miniatures Art Style** blueprint (`R:\Chill Stuff\Blueprints`):
   - Real macro tilt-shift diorama / 1960s–1970s injection-molded matte scuffed plastic vintage playset figures.
   - Action-movie style original title text when desired — **no** trademarked logos (`007`, etc.) and **no** anatomical impossibilities.
2. Save to `Shared\Published\<RepoName>\.github\cover.jpg`.
3. Set `"coverUrl"` in the repo's `golem_catalog.json`:
   ```json
   "coverUrl": "https://raw.githubusercontent.com/Golem-and-Kiln/<RepoName>/main/.github/cover.jpg"
   ```
4. Sync local caches:
   - `Kiln\userdata\media\<game-key>_cover.jpg` (+ `CoverFileName` / `CoverIsCustom: true` in `game_metadata.json`, clearing stale thumbs).
   - `Golem\GolemData\artwork\<game-id>\cover.jpg` (+ `cover_source.txt` containing the exact `coverUrl`).
5. Replace any `<h1>` text title with the centered 2-column `<table>` placing `<img src=".github/cover.jpg" alt="<Title>" width="240" />` on the left and the 2×2 badges, `Vibe coded by SheeshFr`, Golem logo, and **`Play it on Golem`** on the right.
6. **Hero Banner (`.github/hero.jpg`):** Follow [miniature-game-artwork.md](miniature-game-artwork.md) to create a panoramic (`~2:1` to `3.1:1`) miniature remake of an actual in-game screenshot with zero UI/HUD/text, save to `.github/hero.jpg`, add `"heroUrl"` in `golem_catalog.json`, and place `<p align="center"><img src=".github/hero.jpg" alt="<Game Title> Banner" width="100%" /></p>` directly between the `-SheeshFr` author quote block and `## Kiln Decomp Progress` (**no `---` divider** between the banner and `## Kiln Decomp Progress`).

### 2. 2×2 Progress & Status Badges
Status labels stay 100% aligned across Kiln, GitHub topics/badges/releases, and Golem:

| Status | Kiln State | GitHub Topics | Release |
| :--- | :--- | :--- | :--- |
| **Finished** | Gold star ★ (`CustomCardLabel: null`) | `golem-finished`, `golem-playable` | `prerelease: false` |
| **Playable** | `"Playable"` label | `golem-playable` | `prerelease: true` |
| **Working / WIP** | Neither | *(none)* | *(none)* |

Refresh SVGs directly via:
```powershell
& "R:\Golem and Kiln\Kiln\tools\update_published_badges.ps1" -Repo "<RepoName>" -Playable $true -Finished $true
```

### 3. Mod Spice Scale & `scale head` (`.github/badges/spice-scale.svg`)
Everything is blueprinted in `tools/generate_spice_scale.py` — the **only** per-game asset you create is the **`scale head`**.

| Level | Centered Header Text | Color | Meaning |
| :---: | :--- | :--- | :--- |
| `1` | `Mostly QoL` | `#22C55E` | Near-vanilla; modern controls, FOV, camera, and QoL |
| `2` | `Light Mods` | `#84CC16` | QoL plus small targeted gameplay tweaks |
| `3` | `Moderate Mods` | `#EAB308` | Noticeable gameplay, balance, or mechanic changes |
| `4` | `Heavy Mods` | `#F97316` | Major overhaul of core systems/feel |
| `5` | `Total Conversion` | `#EF4444` | Substantially reimagined game |

**Copy-Paste `scale head` Prompt Template:**
```text
Create a clean 1:1 square floating-head cutout icon in the exact Miniatures Art Style
(1960s/1970s injection-molded matte scuffed plastic vintage playset toy figurine photography).

Subject: <CHARACTER / ICONIC ITEM> — <expression / key cues>.
CRITICAL cutout requirements:
- HEAD ONLY (or iconic item only) — ZERO neck, ZERO collar, ZERO bowtie, ZERO clothing, ZERO shoulders.
- Upright, centered in 1:1 square with generous white margin on all four sides (~65-72% height).
- Pure flat uniform solid #FFFFFF white background — zero gradient, zero shadow, zero frame, zero text.
```

**Generate `.github/badges/spice-scale.svg`:**
```powershell
python "R:\Golem and Kiln\Kiln\tools\generate_spice_scale.py" `
  --level <1..5> `
  --head "<path_to_scale_head_img>" `
  --out "R:\Golem and Kiln\Shared\Published\<RepoName>\.github\badges\spice-scale.svg" `
  --alt "<Description>"
```
The script automatically flood-fill keys out the `#FFFFFF` background with edge feathering and de-fringing (zero white halo on GitHub Dark Mode), trims tightly, and places the raw transparent **scale head** right above the active notch dot on the arched green → red 5-notch pepper scale.

### 4. Author Quote Block (Spill → Tight Blend)
1. Casually spill out everything you're thinking about the game and how the PC port differs from vanilla.
2. Repackage that raw dump inside a Markdown blockquote (`>`) directly beneath the scale:
   - Keep the author's real, casual voice (never stiff or corporate).
   - Retain every detail the author cared enough to share.
   - Blend in the technical oomph from the actual decomp/port mods (e.g., mod IDs, RT64 features, control overrides).
   - Keep it as short as possible — **use bullet points (not paragraphs)** for lists of changes.
   - **Always end with** `> -[SheeshFr](https://github.com/sheeshfr)` (no space after `-` so GitHub renders literal `-SheeshFr` linked to the profile).

### 5. Kiln Decomp Progress Table & Legal Notice
- Copy exact file count, line count, function/symbol counts, and struct/field/global counts from `kiln_decomp/docs/progress/summary.json` (and `GUIDE.md`).
- List only non-empty `kiln_decomp/src/game/<subsystem>/` folders in the table.
- Keep the standard clean-room legal notice at the bottom verbatim.

### 6. Visual Preview, Clean-Room Check & Publish
1. Render `spice-scale.svg` on both GitHub Dark (`#0d1117`) and Light (`#ffffff`) backgrounds (e.g., headless Chrome `--headless=new --screenshot`) to confirm zero white halo, clean alignment, and crisp typography.
2. Confirm zero ROMs, ISOs, `.exe`/`.dll`/`.pdb`, or `drop rom here/` folders are staged.
3. Publish & sync topics/badges/release zip via:
   ```powershell
   & "R:\Golem and Kiln\Kiln\tools\publish_game_release.ps1" -Game "<RepoName>" -MarkFinished -Notes "<summary>"
   ```
   (Use `-MarkPlayable` for Beta pre-releases.)

### 7. Add to the `Golem-and-Kiln` Org README Showcase (Finished Games Only)
Once a game is marked **Finished**, add its custom `.github/cover.jpg` to the centered **Finished PC Ports** grid on `Golem-and-Kiln/.github/profile/README.md`:
- **Rows of 4:** Centered `<div align="center">` grid using one `<p>` row per 4 covers (`width="180"`, separated by `&nbsp;&nbsp;`). Once 4 covers are filled, start a new `<p>` row.
- **Newest first:** New **Finished** games are always prepended to the **front** of the list (slot 1, row 1), shifting older games right and down.
- **Automatic sync:** `publish_game_release.ps1 -MarkFinished` runs `tools/update_org_finished_showcase.ps1` automatically, or invoke it directly:
  ```powershell
  & "R:\Golem and Kiln\Kiln\tools\update_org_finished_showcase.ps1" -RepoName "<RepoName>" -Title "<Display Title>"
  ```
