---
id: native-display-aspect
title: Native Resolution & Aspect Ratio
category: Display Standard
platforms: n64, ps1, ps2, pc
genre: Prerequisite
donor_game: Eternal Ring
donor_port_rel: pc port/Eternal Ring
summary: Mandatory built-in standard for every Golem PC port — detect native screen resolution (including 16:10 Steam Deck / Legion Go S and ultrawide), honor Golem display env hints, and scale Hor+ 3D + 2D HUD without stretching or letterboxing.
tags: display, resolution, aspect-ratio, 16:10, widescreen, ultrawide, hor-plus, steam-deck, legion-go, universal
---

# Native Resolution & Aspect Ratio

> **Built-In Standard (Auto-Included):** This capability is a **mandatory baseline requirement** automatically built into every Golem PC port (`N64`, `PS1`, `PS2`, `PC`). Never hardcode `16:9` projection math, window dimensions, or HUD bounds—handhelds such as Steam Deck (`1280×800`) and Legion Go S (`1920×1200`) run `16:10`, while desktop monitors span `4:3`, `16:10`, `16:9`, and `21:9+`.

---

## Blueprint Checklist

- **Honor Golem Display Hints First:** Read `GOLEM_DISPLAY_WIDTH`, `GOLEM_DISPLAY_HEIGHT`, and `GOLEM_DISPLAY_ASPECT` passed by Golem on launch when creating borderless/fullscreen windows and initial projections (vital under SteamOS Gamescope / Proton where OS display queries can report nested or fallback modes).
- **Standalone Self-Detection Fallback:** When launched directly without Golem, query `SDL_GetCurrentDisplayMode` / `SDL_GetDesktopDisplayMode` and dynamically track the live window / Vulkan swapchain dimensions (`out_w`, `out_h`) every resize or mode change.
- **Zero-Stretch Hor+ 3D Projection:** Compute live aspect `A = clamp(out_w / out_h, 4/3, 3.6)` (or `4/3` when widescreen is disabled) and scale horizontal projection by `S = (4/3) / A` so `16:10` (`S = 5/6 = 0.8333`) expands FOV cleanly without vertical cropping or horizontal squish.
- **Unstretched 2D UI & HUD Anchoring:** Keep full-screen 2D menus centered inside an unstretched `4:3` virtual box (`box_w = out_h * 4/3`) while anchoring edge HUD elements cleanly to the true left/right screen edges using live `port_widescreen_aspect()` / `port_widescreen_x_scale()`.
- **Unified Render Target Scaling (RT64 / PCR):** Configure N64 RT64 with `AspectRatio::Expand` on both `aspectRatio` and `extAspectRatio` (never hardcode `extAspectTarget = 16.0 / 9.0`), and scale PS2 `port_gs_native_scale_x()` / `port_video_fit()` against live aspect.
- **User-Adjustable Field of View (FOV) Slider:** Every 3D port must enable the `Display -> Screen & View` **Field of View** slider (`d.has_fov = true`), persist `display.fov` in `settings.json`, and scale 3D projection live without affecting 2D HUD or ortho menus.

---

## 1. Golem -> Game Display & Input Handoff Contract

When Golem (`GameLauncherService`) launches **any** PC port (both native Linux binaries and Windows binaries under Proton):

| Environment Variable | Example (`Legion Go S`) | Example (`Steam Deck`) | Purpose |
| :--- | :--- | :--- | :--- |
| `GOLEM_DISPLAY_WIDTH` | `1920` | `1280` | Active physical/Gamescope display width in pixels |
| `GOLEM_DISPLAY_HEIGHT` | `1200` | `800` | Active physical/Gamescope display height in pixels |
| `GOLEM_DISPLAY_ASPECT` | `1.600000` | `1.600000` | Precomputed `width / height` floating-point ratio |
| `GOLEM_GAMEPAD_MODE` | `1` | `1` | `1` inside Gaming Mode or when a gamepad is active (hide OS cursor on frame 1) |

Ports must validate `width` (`640..7680`) and `height` (`480..4320`), fall back gracefully to `SDL_GetDesktopDisplayMode` / `SDL_GetCurrentDisplayMode` when unset, and always prioritize the **live drawable/swapchain extent** (`out_w × out_h`) once a window is mapped or resized.

---

## 2. Aspect Math Reference (PS2 & N64)

### PS2 (`ps2-port-core`: `host.h`, `video.c`, `gs.c`, `ps2_recomp_pc_hooks.h`)

```c
float port_widescreen_aspect(void);  /* 4/3 when off; else clamp(live_w / live_h, 4/3, 3.6f) */
float port_widescreen_x_scale(void); /* 1.0 when off; else (4.0f / 3.0f) / port_widescreen_aspect() */
```

- **16:9 (`1920×1080`):** `aspect = 1.7778`, `x_scale = 0.7500` (`3/4`)
- **16:10 (`1920×1200` / `1280×800`):** `aspect = 1.6000`, `x_scale = 0.8333` (`5/6`)
- **21:9 (`3440×1440`):** `aspect = 2.3889`, `x_scale = 0.5581`
- **3D Projection (`ViewScreenTracker::writeEntry`):** Multiply `orig_ax` by `port_widescreen_x_scale()` instead of a fixed `0.75f`, and track `last_ws_scale_` in `refreshIfChanged()` so live window resizes update active matrices immediately.
- **2D GS Squeeze & Native X Scale (`gs.c`):**
  - `squeeze_x`: `x = anchor + (int)lround((double)(x - anchor) * (double)port_widescreen_x_scale())`
  - `port_gs_native_scale_x`: `(int)ceilf((float)s * (port_widescreen_aspect() / (4.0f / 3.0f)))`

### N64 (RT64 + Host Windowing)

- Never set `uc.extAspectRatio = RT64::UserConfiguration::AspectRatio::Manual` with `uc.extAspectTarget = 16.0 / 9.0` (which letterboxes `16:10` screens vertically). Set **both** `uc.aspectRatio` and `uc.extAspectRatio` to `RT64::UserConfiguration::AspectRatio::Expand` when widescreen is enabled.
- Derive initial borderless window dimensions from `(GOLEM_DISPLAY_WIDTH, GOLEM_DISPLAY_HEIGHT)` before falling back to `SDL_GetDesktopDisplayMode`, and dynamically compute `aspect_scale = clamp((w / h) / (4/3), 1.0f, 3.0f)` for culling/frustum extensions (`ArmRenderer_GetWidescreenAspectScale`, `cvl_get_widescreen_x_scale`).

---

## 3. FOV Scaling Reference (N64 & PS2)

- **N64 (`45..90°` vertical FOV, default `60°`, `show_hfov_calc = true`):**
  - **Primary (`guPerspectiveF` hook):** Ratio-scale `fovy` (`$a2` / `ctx->r6`) by `user_fov / 60.0f` clamped to `[15°, 115°]` when `orig_fovy` is in `[15°, 110°]`. Used by `007 TWINE`, `Castlevania: Legacy of Darkness`, and `Jet Force Gemini`.
  - **Fallback (`G_MTX_PROJECTION` GBI wrapper):** When a game inlines perspective math (e.g., `Armorines`, `Body Harvest`), wrap `hleGBI->map[G_MTX]` (`0xDA` F3DEX2, `0x01` F3DEX1), verify a 3D perspective matrix (`|m33| < 0.05 && m23 < -0.25 && m00 > 0.05 && m11 > 0.05`), temporarily scale `m00` & `m11` by `tan(30°) / tan(user_fov * 0.5°)` in `s15.16` `FixedMatrix` (`integer[i][j ^ 1]`, `frac[i][j ^ 1]`), call the original handler, and immediately restore the original 64 bytes.
  - **Frustum Culling Expansion:** Where custom horizontal cull bounds exist (e.g., `cvl_widescreen_cull_bound_hi`), multiply by `max(tan(user_fov * 0.5°) / tan(30°), 1.0)` so wide FOV never pops geometry at the screen edges.
- **PS2 (`70..120°` horizontal FOV, default `80°`):** Scale guest projection focal length in `ViewScreenTracker` via `port_fov_scrz()`.

---

## 4. Verification Matrix

- **`1280×800` (`16:10`, Steam Deck):** Full borderless fill, zero black top/bottom bars, round spheres/HUD icons stay circular.
- **`1920×1200` (`16:10`, Legion Go S):** Native sharp UI and 3D fill with zero `16:9` vertical squish or letterboxing.
- **`1920×1080` (`16:9`) & `3440×1440` (`21:9`):** Expanded horizontal FOV without stretching menus (`4:3` centered hitboxes remain accurate).
- **`4:3` Toggle / Classic Mode:** Cleanly restores exact `4:3` (`x_scale = 1.0`) without restarting the game.
