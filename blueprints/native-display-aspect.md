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

> **Built-In Standard (Auto-Included):** This capability is a **mandatory baseline requirement** automatically built into every Golem PC port (`N64`, `PS1`, `PS2`, `PC`). Never hardcode `16:9` projection math, window dimensions, or HUD bounds—handhelds such as Steam Deck (`1280×800`) and Legion Go S (`1920×1200`) run `16:10`, while desktop monitors span `4:3`, `16:10`, `16:9`, and `21:9+`. For **all UI, HUD, overlay, vignette, wipe, reticle, and menu changes**, also follow [responsive-ui-aspect.md](responsive-ui-aspect.md) (mandatory `16:9` + `16:10` verification gate).

---

## Blueprint Checklist

- **Honor Golem Display Hints First:** Read `GOLEM_DISPLAY_WIDTH`, `GOLEM_DISPLAY_HEIGHT`, and `GOLEM_DISPLAY_ASPECT` passed by Golem on launch when creating borderless/fullscreen windows and initial projections (vital under SteamOS Gamescope / Proton where OS display queries can report nested or fallback modes).
- **Standalone Self-Detection Fallback:** When launched directly without Golem, query `SDL_GetCurrentDisplayMode` / `SDL_GetDesktopDisplayMode` and dynamically track the live window / Vulkan swapchain dimensions (`out_w`, `out_h`) every resize or mode change.
- **Zero-Stretch Hor+ 3D Projection:** Compute live aspect `A = clamp(out_w / out_h, 4/3, 3.6)` (or `4/3` when widescreen is disabled) and scale horizontal projection by `S = (4/3) / A` so `16:10` (`S = 5/6 = 0.8333`) expands FOV cleanly without vertical cropping or horizontal squish.
- **Unstretched 2D UI & HUD Anchoring:** Keep full-screen 2D menus centered inside an unstretched `4:3` virtual box (`box_w = out_h * 4/3`) while anchoring edge HUD elements cleanly to the true left/right screen edges using live `port_widescreen_aspect()` / `port_widescreen_x_scale()`.
- **Unified Render Target Scaling (RT64 / PCR):** Configure N64 RT64 with `AspectRatio::Expand` on both `aspectRatio` and `extAspectRatio` (never hardcode `extAspectTarget = 16.0 / 9.0`), and scale PS2 `port_gs_native_scale_x()` / `port_video_fit()` against live aspect.
- **User-Adjustable Field of View (FOV) Slider (Gameplay Only):** Every 3D port must enable the `Display -> Screen & View` **Field of View** slider (`d.has_fov = true`), persist `display.fov` in `settings.json`, scale **only active 3D gameplay cameras** live (never title screens, file/character select, options, pause/inventory menus, map screens, or dedicated UI 3D preview cameras / 2D ortho), **compensate `znear`** proportionally when widening FOV, and drive **frustum-aware, surface-safe camera collision** from live `(eff_fovy, eff_znear, live_aspect)`.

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

- **Gameplay-Only FOV Gating (Mandatory):** Never let user FOV scaling distort menus, pause screens, or UI 3D model/item previews:
  1. **Module / Menu State Gate:** Skip FOV scaling whenever the game is outside live gameplay (title, logos, file/character select, options, game over, pause/inventory overlay active) — while keeping normal in-world NPC/sign dialogue at gameplay FOV so the camera never snaps when talking.
  2. **UI Preview Camera Exclusion:** Skip dedicated UI/menu 3D camera nodes (e.g., Castlevania's `0x801927B8` / `0x801927BC` pause preview cameras) even if rendered during gameplay or pause transitions.
- **N64 (default `60°`, `45..90°` or wider per game e.g. `45..120°` with `100°` default, `show_hfov_calc = true`):**
  - **Primary (`guPerspectiveF` hook):** Ratio-scale `fovy` (`$a2` / `ctx->r6`) by `user_fov / 60.0f` clamped to `[15°, 125°]` when `orig_fovy` is in `[15°, 110°]` — **only after passing Gameplay-Only FOV Gating**. Used by `007 TWINE`, `Castlevania: Legacy of Darkness`, and `Jet Force Gemini`.
  - **Fallback (`G_MTX_PROJECTION` GBI wrapper):** When a game inlines perspective math (e.g., `Armorines`, `Body Harvest`), wrap `hleGBI->map[G_MTX]` (`0xDA` F3DEX2, `0x01` F3DEX1), verify a 3D perspective matrix (`|m33| < 0.05 && m23 < -0.25 && m00 > 0.05 && m11 > 0.05`), temporarily scale `m00` & `m11` by `tan(30°) / tan(user_fov * 0.5°)` in `s15.16` `FixedMatrix` (`integer[i][j ^ 1]`, `frac[i][j ^ 1]`), call the original handler, and immediately restore the original 64 bytes.
  - **Frustum Culling Expansion:** Where custom horizontal cull bounds exist (e.g., `cvl_widescreen_cull_bound_hi`), multiply by `max(tan(user_fov * 0.5°) / tan(30°), 1.0)` so wide FOV never pops geometry at the screen edges.
- **PS2 (`70..120°` horizontal FOV, default `80°`):** Scale guest projection focal length in `ViewScreenTracker` via `port_fov_scrz()`.

### Wide-FOV Anti-Clipping & Surface-Safe Camera Collision (Mandatory for 3D Ports)

Widening FOV increases the near-plane rectangle width & height proportionally to `tan(eff_fovy / 2)`. Without updating near-clip and spring-arm collision math together, wide FOV slices walls/pillars at the screen edges while floor elevation transitions can falsely register as walls and slam the camera inward.

- **FOV-Compensated Near Clip Plane:** When scaling FOV above baseline (`eff_fovy > orig_fovy`), shrink `znear` proportionally so the physical near-plane stays compact without hurting fog/depth precision:
  `znear_eff = clamp(znear * tan(orig_fovy * 0.5°) / tan(eff_fovy * 0.5°), znear_min, znear)` (e.g., `znear_min = 1.0f` in 3rd-person, `0.65f` in 1st-person). Export live `(eff_fovy, znear_eff)` to camera collision code.
- **Frustum-Derived Collision Volume:** Compute `near_h = znear_eff * tan(eff_fovy * 0.5°)`, `near_w = near_h * live_aspect`, and `near_diag = sqrt(znear_eff² + near_w² + near_h²)` every frame. Size spring-arm whisker spread (`whisker_rx >= near_w`, `whisker_ry >= near_h`), wall pullback (`>= near_diag`), 4-corner frustum rays (UR/UL/LR/LL + cardinal whiskers), and post-placement lateral side-wall + backward push-off directly from live FOV and aspect ratio.
- **Static + Dynamic Collision Parity:** Always inspect **both** static world geometry and dynamic actor collision sets (doors, gates, pillars, crates, moving bridges/platforms) in every camera raycast and floor probe — checking only slot `0` silently misses dynamic floors and walls.
- **Surface-Safe Floor vs. Wall Separation (Zero False Zoom-In):** Keep vertical floor probes (multi-sample elevation checks along the spring arm that smoothly lift the camera over bridges, steps, ramps, and raised slabs) strictly separated from wall/ceiling occlusion rays. On wall/ceiling pullback rays:
  1. Filter to wall + ceiling planes only (never floor planes).
  2. Reject walkable floor/slope normals (`normal.y > 0.65`) and ankle-high curb seams near player foot height.
  3. Reject exiting back-faces / thin transition seams (`dot(ray_dir, normal) >= -0.05`).
  4. Never instant-teleport-snap spring-arm distance on transient or single-whisker hits; reserve brisk pull-in + hard eye clamp strictly for confirmed center-ray wall obstructions, and smoothly debounce side/corner grazes.

---

## 4. Verification Matrix

- **`1280×800` (`16:10`, Steam Deck):** Full borderless fill, zero black top/bottom bars, round spheres/HUD icons stay circular.
- **`1920×1200` (`16:10`, Legion Go S):** Native sharp UI and 3D fill with zero `16:9` vertical squish or letterboxing.
- **`1920×1080` (`16:9`) & `3440×1440` (`21:9`):** Expanded horizontal FOV without stretching menus (`4:3` centered hitboxes remain accurate).
- **`4:3` Toggle / Classic Mode:** Cleanly restores exact `4:3` (`x_scale = 1.0`) without restarting the game.
- **Gameplay-Only FOV Check:** Raising FOV (including wide defaults such as `100°`) widens active 3D gameplay smoothly while leaving Title, File/Character Select, Options, Pause, and 3D Inventory Item Preview screens at exact vanilla framing.
- **Wide-FOV Wall & Surface-Transition Check:** At `100°–120°` FOV on both `16:9` and `16:10`, backing up or rotating near walls, pillars, and doorways never clips the near-plane corners through geometry, and walking across floor surface transitions (bridges, stairs, raised slabs, slopes) smoothly lifts camera height with zero sudden zoom-in snaps.
