---
id: miniature-game-artwork
title: Miniature Cover & Banner Artwork
category: Publishing
platforms: all
genre: Prerequisite
donor_game: 007 The World Is Not Enough
donor_port_rel: ../Shared/Published/N64-007-the-world-is-not-enough
summary: How to turn a real cover composition or in-game screenshot into an authentic HO-scale physical miniature diorama for BOTH 2:3 covers (.github/cover.jpg) and panoramic hero banners (.github/hero.jpg) — strict 1:1 miniature remake of the given image (never loose inspiration for a new scene), verbatim Miniatures Art Style anti-AI-slop rules, and GitHub/Golem/Kiln sync.
tags: all, art, cover, banner, hero, miniatures, diorama, publishing, golem, github
---

# Miniature Cover & Banner Artwork

Every **Finished** Golem & Kiln game needs **two** original handcrafted miniature assets before being marked Finished — never ripped retail box art or raw emulator screenshots. **Both** assets use the exact same **Miniatures Art Style** physical diorama standard:

- **Cover:** exact **`2:3`** vertical portrait (`600×900` or `1024×1536`, optional clean title text, no trademarked logos such as `007`) → `.github/cover.jpg`
- **Hero Banner:** panoramic landscape (**`~2:1` to `3.1:1`**, e.g. `1280×640` or `1920×620`, zero UI/HUD/text) → `.github/hero.jpg`

> **Canonical Style Source:** Always pull the exact **Miniatures Art Style** prompt template and hard negatives from `R:\Chill Stuff\Blueprints\BlueprintsData\blueprints.json`.

---

## 1. Core Rule: 1:1 Miniature Version of the Exact Image Given (NOT Inspiration for a New Scene)

Whether you are creating a **2:3 cover** (remaking a cover composition, key art, or scene) **or** a **panoramic hero banner** (remaking an actual in-game screenshot), treat the provided image as a **physical tabletop diorama remake of that exact composition** — never as loose inspiration to invent a new shot.

- **Lock the POV & framing:** If a screenshot is first-person showing only a hand/wrist holding a gun in the lower-right corner, render **only** that hand/wrist and gun. Do **not** pull back to third-person, invent a character's head/body/suit, or widen the room. Same for covers: keep the exact layout, character positions, scale, and silhouettes of the source image.
- **Lock the props & environment:** Keep the same room geometry, wall panels, colors, floor reflections, window frame/stripes, distant backdrop, and shadows.
- **Do not invent dramatic flair:** No Hollywood smoke plumes, no exploding glass theaters, no glowing sparks, and no extra characters/objects that weren't in the source image.
- **Strip unwanted overlays cleanly:** Remove 100% of UI/HUD/watermarks/debug text on both covers and banners, and omit trademarked logos (e.g., `007`) on covers.

---

## 2. How to Avoid "AI Slop" (What Went Wrong & What Actually Works)

On our first TWINE64 banner pass, two mistakes immediately gave the image a slick, glossy CGI / "AI slop" feel — avoid both when generating **either covers or banners**:

1. **Passing a second stylized reference image alongside the source image.** Attaching an existing glossy cover poster next to a screenshot biased the generator toward shiny poster-CGI rendering and caused it to invent a third-person torso, smoke plume, and exploding glass instead of faithfully rebuilding the given shot.
2. **Improvising wording like "glossy painted resin" and "cinematic action shot."** Paraphrasing loses the tactile, imperfect, slightly-toy-like charm of the curated blueprint.

**What fixed it immediately (the exact winning workflow for BOTH covers and banners):**
1. Pass **ONLY the source image being remade** as the reference image — do **not** mix in a second unrelated style-ref image.
2. Use the **verbatim `Miniatures Art Style` blueprint wording** from `R:\Chill Stuff\Blueprints\BlueprintsData\blueprints.json`:
   - **World & Camera:** *"Real macro tilt-shift photograph with rich shallow bokeh depth of field of a weathered miniature tabletop diorama meshing realistic HO-scale (1:87) model-railroad scenery with handmade balsa-wood, basswood, matte cardstock, felt, corrugated-tin, and cardboard crafts."*
   - **Craft Imperfections:** Explicitly ask for visible wood grain, slightly thick matte cardstock seams, faint glue sheen, slight paint scuffing, micro-dust, and imperfect handmade edges. Use warm glowing miniature tungsten/amber LED practical lights and dyed cotton-wool (with internal LED glow) for lamps or fire.
   - **People (Vintage Molded Toy Figurines):** Classic 1960s/1970s injection-molded matte scuffed plastic playset figures belonging to one unified vintage toy set — natural human proportions, **stiffer simplified cylindrical toy limbs and joints**, slightly thickened simplified hands, solid molded matte plastic clothes with simple thick folds, slightly upright toy-like poses, and ~10% more generic vintage-painted toy faces (matte plastic skin, zero pores or glassy realistic eyes, imperfect factory paint wear). Placed directly on the floor with **NO round bases, NO pegs, and NO plastic stands**.
   - **Hard Negatives (keep verbatim):** `NO wooden shadow-box frame, NO tabletop edge, NO hyper-realistic human anatomy/skin, NO hyper-realistic skin/pores, NO fluid custom-posed muscles, NO bespoke hyper-realistic hand/finger sculpting, NO delicate tailored cloth, NO wax-figure hyper-likeness, NO Pixar/chibi/Funko/LEGO cartoon faces, NO round bases, NO pegs, NO plastic stands, NO wargame plinths, NO 2D illustration, NO slick glossy CGI, NO invented smoke/explosions/props, NO text, NO UI, NO HUD.` (For covers that intentionally include clean title text, allow **only** that title and forbid trademarked logos, UI, and HUD.)

---

## 3. Cover vs. Banner Format Specs & Approval Flow

| Asset | Aspect / Size | Repo Path | Text / Overlay Rules |
| :--- | :--- | :--- | :--- |
| **Cover** | Exact **`2:3`** vertical portrait (e.g., `600×900` or `1024×1536`) | `.github/cover.jpg` | Optional clean action-style title text; **no** trademarked logos (e.g., `007`), **no** UI/HUD |
| **Hero Banner** | Panoramic **`~2:1` to `3.1:1`** (e.g., `1280×640` or `1920×620`) | `.github/hero.jpg` | **Zero** UI/HUD/text overlays; keep focal action clear of Golem's left-side `142×212` cover card and bottom 20% fade into `#0F0F11` |

1. Image generators cap landscape output at **`16:9`**, so for banners compose the diorama with all critical subjects (faces, hats, focal action, weapon) inside the middle horizontal band.
2. Show the user **both** the proposed crop and the uncropped render first so they can approve it or crop it themselves.
3. **If the user sends back their own crop, use that exact file verbatim** — never re-crop or re-compress it.

---

## 4. Storage & Sync Standard (GitHub → Golem & Kiln)

- **Game Repo:** Save both to `.github/cover.jpg` and `.github/hero.jpg` inside `Shared/Published/<RepoName>/`.
- **`golem_catalog.json`:** Set both:
  - `"coverUrl": "https://raw.githubusercontent.com/Golem-and-Kiln/<RepoName>/main/.github/cover.jpg"`
  - `"heroUrl": "https://raw.githubusercontent.com/Golem-and-Kiln/<RepoName>/main/.github/hero.jpg"`
- **Golem Cache:** `Golem/GolemData/artwork/<game-id>/cover.jpg` (+ `cover_source.txt`) and `hero.jpg` (+ `hero_source.txt`). Golem auto-syncs updated `coverUrl` and `heroUrl` assets on catalog refresh via `BoxArtScraperService` (Tier 0a) and `{kind}_source.txt` comparison.
- **Kiln Cache:** `Kiln/userdata/media/<game-key>_cover.jpg` and `<game-key>_hero.jpg` (remove stale `.png`/`.webp` variants and thumbs) + update `"CoverFileName"`, `"HeroFileName"`, and `"CoverIsCustom": true` in `Kiln/userdata/game_metadata.json`.
- **README Placement:** Once `.github/hero.jpg` exists, embed `<p align="center"><img src=".github/hero.jpg" alt="<Game Title> Banner" width="100%" /></p>` directly between the `-SheeshFr` author quote block and `## Kiln Decomp Progress` (**omit** the `---` divider below the banner).
