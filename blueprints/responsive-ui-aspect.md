---
id: responsive-ui-aspect
title: Resolution & Aspect-Relative UI
category: UX Standard
platforms: all
genre: Prerequisite
donor_game: Jet Force Gemini
donor_port_rel: pc port/Jet Force Gemini (U) [!]
summary: Mandatory cross-system standard for every UI, HUD, overlay, vignette, wipe, reticle, and menu change — compute all bounds, scales, anchors, and stretches relative to the live resolution and aspect ratio (16:10 handhelds, 16:9 desktops/TVs, 4:3, 21:9) so nothing is ever debugged twice.
tags: all, n64, ps1, ps2, pc, ui, hud, overlay, vignette, widescreen, 16:10, 16:9, aspect-ratio, resolution, responsive, universal, prerequisite
---

# Resolution & Aspect-Relative UI

> **Built-In Standard (Auto-Included):** Whenever a user asks for **any** UI, HUD, overlay, vignette, screen wipe, fade, reticle, cursor, letterbox, or menu change on **any** platform (`N64`, `PS1`, `PS2`, `PC`), every coordinate, scale, anchor, margin, and full-screen stretch **MUST** be computed dynamically from the **live drawable resolution (`out_w × out_h`) and live aspect ratio (`A = out_w / out_h`)**. Never hardcode `16:9`, `1280×720`, `1920×1080`, or fixed pixel offsets — the user actively tests across **both `16:10`** (handhelds like Steam Deck `1280×800` and Legion Go S `1920×1200`) **and `16:9`** (desktop/TV `1280×720`, `1920×1080`, `2560×1440`, `3840×2160`), as well as `4:3` and `21:9+`. Fixing something once with relative math eliminates debugging it twice.

Pairs directly with [native-display-aspect.md](native-display-aspect.md) (display initialization, Hor+ 3D projection, and FOV scaling) and [universal-menu-mouse-ux.md](universal-menu-mouse-ux.md) (4:3 centered menu hitboxes and cursor mapping).

---

## Blueprint Checklist

- **Zero Hardcoded Aspect or Resolution Constants:** Never hardcode `16.0f / 9.0f`, `0.75f`, `1280`, `720`, or fixed pixel margins for any UI/overlay element. Always derive scale and bounds from live swapchain / window dimensions (`out_w`, `out_h`) and `GOLEM_DISPLAY_WIDTH` / `GOLEM_DISPLAY_HEIGHT` / `GOLEM_DISPLAY_ASPECT`.
- **Full-Screen Overlays Stretch Edge-to-Edge:** Vignettes, screen wipes, fades, noise passes, damage flashes, and cinematic masks MUST span the full live viewport width and height (`0..out_w`, `0..out_h`) at every aspect ratio (`4:3`, `16:10`, `16:9`, `21:9+`).
- **Edge-Anchored HUD Keeps Element Aspect:** Health bars, ammo counters, minimaps, compasses, and corner icons anchor to the true live left/right/top/bottom edges using relative offsets without stretching icons horizontally.
- **Centered Menus Stay Unstretched:** Logos, title prompts, clickable lists, keyboards, and file-select grids remain centered inside an unstretched `4:3` virtual box (`box_w = out_h * (4/3)`) synchronized 1:1 with `WindowToVirtualUI` mouse hitboxes.
- **Host/ImGui Overlays & Reticles Scale by Live Height:** Dear ImGui overlays (`golem-overlay`), notifications, debug pills, and custom reticles scale from live viewport height with fractional margins.
- **Verify Both `16:9` AND `16:10`:** No UI, HUD, or overlay change is considered complete until it is checked at **both `16:9` and `16:10`** (plus `4:3` when touching menus or aspect toggles).

---

## 1. The 4 UI Categories & Exact Relative Rules

| UI Category | Examples | Scaling / Anchoring Rule |
| :--- | :--- | :--- |
| **1. Full-Screen Overlays & Masks** | Vignettes, circular irises, screen wipes, fade quads, flash/damage tints, full-frame letterboxes | **Edge-to-edge live stretch:** Match live viewport `(0, 0) → (out_w, out_h)` dynamically.<br>• **N64 (RT64):** Ensure ortho matrices stay `Projection::Type::Orthographic` and apply `G_EX_ASPECT_STRETCH` + full-FB scissor widening (for 2D ortho meshes) or `ExtendedAlignment` with `G_EX_ORIGIN_LEFT` / `G_EX_ORIGIN_RIGHT` (for `G_TEXRECT` / `G_FILLRECT`).<br>• **PS2 (`ps2-port-core`):** Scale span by `port_gs_native_scale_x()` / live viewport width.<br>• **PS1 / PC:** Draw fullscreen quad in NDC `[-1..+1]` or `[0..out_w, 0..out_h]`. |
| **2. Edge-Anchored HUD** | Health/armor bars, weapon icons, ammo readouts, radar/minimap, objective trackers | **Anchor to live edges, unstretched aspect:** Offset from left (`0`) or right (`out_w`) edge using `(out_h / ref_h)` scale for element size and fractional margin. Keep circles and icons round at `16:10`, `16:9`, and `21:9`. |
| **3. Centered Menus & Clickable Grids** | Title logos, `PRESS START`, Start/Pause/Options menus, on-screen keyboards, inventory grids | **Centered unstretched `4:3` virtual box:** `box_w = out_h * (4/3)`, `box_x = (out_w - box_w) * 0.5`. Feed the exact same box math to `WindowToVirtualUI` so mouse hover/click hitboxes never drift between `16:10`, `16:9`, and `21:9`. |
| **4. Host/ImGui Overlays & Reticles** | `F1` Golem Overlay, FPS/fast-forward pills, toasts, aiming crosshairs, cursors | **Height-relative scaling:** Base scale on live height (e.g. `eff_h / 580.0f` in `golem-overlay`) and position using `ImGui::GetIO().DisplaySize` fractions — never fixed pixel coordinates. |

---

## 2. N64 / RT64 Pitfall: Homogeneous-Scaled Orthographic Matrices

Discovered and fixed in **Jet Force Gemini** (`pc port/Jet Force Gemini (U) [!]/port/rt64_gbi_f3djfg.cpp`):

- **Symptom:** A full-screen 2D ortho vignette (`x = [-160..+160], y = [-120..+120]`) drawn behind the live 3D widescreen corridor gets squeezed to a centered `4:3` box with exposed 3D strips visible on the left and right edges.
- **Root Cause:** Some engines (such as Rareware's `camStandardOrtho` / `camCopyOrthoMatrix`) emit a **homogeneous-scaled orthographic matrix** where `diag(1, 1, 0, halfW)` has `m[3][3] = halfW` (`160.0f` at `320×240`, `224.0f` at `448×336`) instead of `1.0f`. RT64's `isMatrixViewProj(m)` tests `abs(1.0f - m[3][3]) >= 1e-6f`, **misclassifies the 2D ortho matrix as a perspective ViewProj matrix**, runs `matrixDecomposeViewProj()`, and overwrites `projMatrix[3][3] = 0.0f`. As a result:
  - `rsp->getCurrentProjectionType()` returns `Projection::Type::Perspective` instead of `Projection::Type::Orthographic`.
  - Any `isTrue2DOrtho` / fullscreen overlay detector silently fails.
  - RT64 compresses the overlay to `4:3` via `1 / aspectRatioScale`.
- **Clean Resolution-Agnostic Fix:**
  1. In the GBI projection load handler (`dstSlot == 0`, `!doMul`), detect pure orthographic matrices (`|m[0][3]| < 1e-4 && |m[1][3]| < 1e-4 && |m[2][3]| < 1e-4 && m[3][3] > 1e-4`) and normalize all elements by `1.0f / m[3][3]` (pinning column 3 to `(0, 0, 0, 1)`) before storing and calling `rsp->matrixCommon(...)`.
  2. When checking whether a 2D ortho vertex batch spans the full framebuffer width, **project every vertex through `projM` and the active `RSPViewport`** to N64 screen coordinates `[0..fbW]` instead of comparing raw vertex `x` against hardcoded `±160`. That works identically across `320×240`, `448×336`, or shifted ortho origins.
  3. Push `G_EX_ASPECT_STRETCH` and widen the scissor to `fbW * 4` only for fullscreen-spanning batches, and pop immediately afterwards so non-fullscreen 2D menus/logos remain unstretched and centered.

---

## 3. Mandatory Dual-Aspect Verification Gate

Before marking **any** UI, HUD, overlay, vignette, or menu task done, verify at **both** primary aspect ratios using `GOLEM_DISPLAY_WIDTH` / `GOLEM_DISPLAY_HEIGHT` (plus `4:3` if menu hitboxes or toggles changed):

1. **`16:9` (`1280×720` or `1920×1080`):**
   - Full-screen overlays reach pixel `x = 0` to `x = width - 1` with zero exposed side strips.
   - Menus/logos stay centered and unstretched; mouse hitboxes align visually.
2. **`16:10` (`1280×800` or `1920×1200`):**
   - Full-screen overlays reach pixel `x = 0` to `x = width - 1` with zero top/bottom letterboxing and zero exposed side strips.
   - Edge HUD stays cleanly pinned inside the viewport with circular icons remaining round.
3. **Diagnostic Screenshots Must Preserve Native Aspect:** Never force screenshot exporters to hardcoded `1280×720` max bounds — pass the live captured `(sw, sh)` so `16:10` captures verify true `16:10` output.
