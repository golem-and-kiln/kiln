# 303 — Golem Universal Menu Mouse UX Boilerplate Standard

> **GDDS Call Number:** `303` (Microcodes, UI & Porting Boilerplate)  
> **Parent Shelf:** [`000_N64_GDDS_INDEX.md`](../000_catalog/000_N64_GDDS_INDEX.md)  
> **Workflow Standard:** [`agent_docs/PC_PORT_WORKFLOW.md`](../../../../PC_PORT_WORKFLOW.md)  
> **Reference Implementations:** `R:\Golem\pc port\Jet Force Gemini (U) [!]\port\menu_mouse.cpp`, `R:\Golem\pc port\007 The World Is Not Enough\port\twine_libultra_shims.cpp` (`twine_hook_mouse_menu_hover`), `port/cursor.cpp`
> **Companion Blueprint:** `R:\Golem\blueprints\universal-menu-mouse-ux.md`

---

## 1. Universal Console-to-Mouse Contract ("A Button / B Button + PC Layers")

Every Golem PC port across all control profiles (`Retro`, `Modern Twin Stick`, `Mouse & Keyboard`, `Custom`) must support mouse navigation in game menus with zero configuration:

1. **Point-to-Select (Hover):** Moving the mouse onto any menu item, icon, save slot, key cell, carousel arrow, or Yes/No choice selects/highlights that item immediately.
2. **Left-Click (`SDL_BUTTON_LEFT`) = Accept (`A` / `Cross` / `Start`):**
   - Confirms the hovered/selected item.
   - Clicking blank space on Press-Start / splash / credits screens advances (`START` / `A`).
   - Clicking blank space on multi-item menus must consume the click cleanly without confirming a wrong option.
   - On inline toggle/cycle sub-screens (e.g., Stereo, 2P Split, Screen Mode, Cheats), Left-Click cycles/toggles the value forward.
3. **Right-Click (`SDL_BUTTON_RIGHT`) = Back / Cancel (`B` / `Circle`):**
   - Steps back one menu level, cancels confirmation prompts, or closes the pause menu.
4. **PC-Native Layers:**
   - **Scroll Wheel Navigation:** Mouse wheel up/down steps vertical lists/carousels or adjusts active numeric/volume sliders.
   - **Secondary-Axis / C-Button Scrollbars (Right Stick + Wheel + Click-and-Drag):** When a text/list scroll pane (Objectives, Briefings, Dossiers, Cinematics) binds scrolling to secondary console buttons (`C-Up`/`C-Down`, `L2`/`R2`) instead of D-Pad Up/Down, wire **Right Stick Y** in Modern profiles (without leaking horizontal `C-Left`/`C-Right`), route **mouse scroll wheel** to the pane's actual scroll input slots (`filter_mode`-aware), and support **click-and-drag** on the scrollbar thumb/track (plus click-and-hold on scroll arrows).
   - **Slider Click & Drag:** Holding/clicking on the left or right half of horizontal slider bars decrements/increments continuously.
   - **Non-Fighting Hybrid Input:** Hover hit-testing only updates game selection when pointer movement exceeds `>= 1 px` from the last processed position, so an idle cursor never overrides D-pad / analog-stick / keyboard focus.
   - **Menu-Aware Cursor Capture Handoff & Anti-Flash Hardware Cursor:** Entering any menu releases `SDL_SetRelativeMouseMode(SDL_FALSE)` and enables the canonical N64 `12×19` retro pixel cursor (the universal default across all `N64`, `PS1`, `PS2`, and `PC` ports unless a console/game-specific cursor image replacement is configured—currently *King's Field IV* only; auto-hiding after `1,000 ms` of inactivity so controller-only users never see a lingering pointer). Pad the `SDL_CreateColorCursor` RGBA32 surface to square power-of-two dimensions (`32×32` if `w ≤ 32 && h ≤ 32`, else `64×64`) so Windows DWM keeps the hardware cursor active over Vulkan/D3D12 swapchains, track activity with an explicit `bool g_has_activity` + raw `SDL_GetTicks()` (never `SDL_GetTicks() | 1u`, which causes `Uint32` underflow cursor flashing on even ms), and call `*_Cursor_Reapply()` on `SDL_WINDOWEVENT_ENTER`/`FOCUS_GAINED`. Returning to gameplay re-engages relative capture for mouse-aim profiles.
   - **Gameplay Fire/Aim Suppression in Menus:** Suppress `mouse_lmb_held` / `mouse_rmb_held` -> gameplay N64/PS2 buttons (e.g., `Z` / `R`) while in menus so menu clicks cannot trigger quick-save or weapon actions.
   - **Overlay Precedence:** Pause all game menu mouse injection when `F1` Settings or `F12` Bug Report overlays are open.
   - **Direct Keyboard Entry on On-Screen Keyboards:** When an active menu opens an on-screen text/name entry screen (e.g., File Select *Enter Game Label*), accept direct PC keyboard input (`A–Z`, `0–9`, `-`, `.`, `Space`, `Backspace`, `Enter` -> Confirm/End, `Escape` -> Back). Isolate mapped pad-keyboard bindings (`WASD`/face buttons) while typing mode is active, release held keyboard pad bits on transition into typing mode, and pulse characters through a mutex-protected queue (`N`-poll hold + `N`-poll release gap) onto the game's native key-selection handler so rising-edge `joyGetPressed` handling, cursors, SFX, and key-tilt animations work authentically—including repeated letters and consecutive backspaces.
   - **Click / Any-Button Opening Intro Advance:** Unskippable multi-segment opening splash/logo/FMV intros should advance cleanly one segment per mouse click, keyboard press (excluding modifiers/`F`-keys), or controller button press (using rising-edge detection plus a short cooldown so one input never skips multiple segments at once), letting the game's own thread execute final transition/cleanup cleanly.

---

## 2. Centered 4:3 Virtual UI Projection, DPI Awareness & Live Calibration

N64/PS2 ports using RT64 center 2D/UI elements inside a `4:3` safe region regardless of whether `widescreen` is enabled (`AspectRatio::Expand` keeps 2D/UI centered inside `4:3`, and `AspectRatio::Original` pillarboxes the entire output to the exact same `4:3` box) or if the window is taller than `4:3` (`box_h = fw / (4/3)` letterboxed vertically):

```c
static inline void WindowToVirtualUI(
    float mx, float my, int win_w, int win_h, bool widescreen,
    float *out_x, float *out_y)
{
    (void)widescreen;
    float vx = 160.0f;
    float vy = 120.0f;
    if (win_w > 0 && win_h > 0) {
        const float fw = (float)win_w;
        const float fh = (float)win_h;
        const float aspect = fw / fh;
        const float base_aspect = 4.0f / 3.0f;
        if (aspect > (base_aspect + 0.001f)) {
            const float box_w = fh * base_aspect;
            const float box_x = (fw - box_w) * 0.5f;
            vx = ((mx - box_x) / box_w) * 320.0f;
            vy = (my / fh) * 240.0f;
        } else if (aspect < (base_aspect - 0.001f)) {
            const float box_h = fw / base_aspect;
            const float box_y = (fh - box_h) * 0.5f;
            vx = (mx / fw) * 320.0f;
            vy = ((my - box_y) / box_h) * 240.0f;
        } else {
            vx = (mx / fw) * 320.0f;
            vy = (my / fh) * 240.0f;
        }
    }
    if (out_x) *out_x = vx;
    if (out_y) *out_y = vy;
}
```

- **Windows Per-Monitor DPI Awareness & Client-Rect Sizing (`main.cpp`):** Enable `DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2` (resolved dynamically from `user32.dll`, falling back to `SetProcessDPIAware()`) **before** `SDL_Init`, and measure swapchain dimensions via Win32 `GetClientRect` (falling back to `SDL_GetWindowSize`) so OS cursor pixels, `SDL_MOUSEMOTION`, cursor sizing (`JfgCursor_Init(desk_h)`), and RT64 swapchains always share `1:1` native physical coordinates without DPI or border drift.
- **Live Screenshot Calibration:** Calibrate every 2D and 3D menu screen hitbox from live captured screenshots rather than estimated world/screen bounds (for example, 3D perspective carousels/grids like `mod_042` File Select `nx ∈ [73..248]`, `ny ∈ [170..200]` and the arched 41-key Enter Name keyboard).
- Pixels in the widescreen/pillarbox side margins yield `vx < 0` or `vx > 320`, while `(160, 120)` is always exact screen center regardless of monitor aspect ratio.

---

## 3. Pulse Injection & Input Threading Model (`N64ModernRuntime`)

N64 games frequently update menus at 20–30 FPS while `ultramodern`'s SI/controller poll runs at 60 Hz (`bridge_get_input(controller_num == 0)`):
- Enqueue button clicks (`accept_polls`, `back_polls`) as a **3-poll down pulse** (~50 ms) protected by a mutex in `port/menu_mouse.cpp`, decremented inside `ApplyToPad` on Port 0 polls.
- Keep `main.cpp` UI polling completely free of click loss: record SDL window events (`SDL_MOUSEMOTION`, `SDL_MOUSEBUTTONDOWN`, `SDL_MOUSEBUTTONUP`, `SDL_MOUSEWHEEL`) with exact window size `(ww, wh)` whenever `!overlay_open`.
- For RDRAM inspection/hover writes on N64ModernRuntime word-swapped LE memory:
  - 8-bit access at virtual address `va`: `rdram[(va - 0x80000000u) ^ 3u]`
  - 16-bit access: `*reinterpret_cast<uint16_t *>(&rdram[(va - 0x80000000u) ^ 2u])`
  - 32-bit `s32`/`u32`/`f32` access: direct aligned read/write at `rdram[va - 0x80000000u]`.
  - Dynamically resolved code overlays (`runlink`): look up current runtime VRAM via `jfg_overlays_find_ram_by_rom(rom_addr)` rather than assuming a static `0x81xxxxxx` base address.
- **Resident Overlay Dispatch Rule:** Engines like Rare's `runlink` loader can keep prior menu overlays (such as `mod_063`) resident in RAM after leaving a screen, so checking overlay presence alone causes stale overlays to shadow active sub-screens (like `mod_037` Options). Always dispatch active menu handlers by authoritative engine state (`pause_mode = gEngineStateVar_267`, `front_mode = gEngineDataVar_342` where `3 = Start, 4 = Options, 6 = MultiMode, 16 = In-Game HUD, 24 = File Select`) before looking up the matching overlay's `ram_addr`.

---

## 4. Jet Force Gemini Menu Map (Verified Reference)

- **Engine State Dispatchers (`.main` RDRAM):**
  - `gEngineDataVar_338` (`0x800A51A0`, `u8`): frontend active flag
  - `gEngineDataVar_342` (`0x800A51B0`, `u8`): `frontGetMode()` (`2 = RareIntro, 3 = StartScreen, 4 = Options, 5 = CharSelect, 6 = MultiMode, 8 = MultiStats, 16 = In-Game HUD, 17 = Credits, 24 = FileSelect/KB`)
  - `gEngineStateVar_267` (`0x800FD7BD`, `s8`): `mainGetPauseMode()` (`!= 0` when paused)

- **Start / Title (`mod_063_frontcleanupstartscreen`, `rom=0x01F84448`):**
  - `state` (`ram + 0xECC`, `s32`), `draw_mode` (`ram + 0xED0`, `s32`), `startscreenOption` (`0x800A5060`, `u8`, `0..2`), `JfgStartMenuItem[3]` (`ram + 0xE70`: `x = 88, 160, 232`, `y = 172`; slot `1` Multiplayer enabled only when `numberOfJoypads >= 2`).
- **Options (`mod_037_frontcleanupoptionspage`, `rom=0x01F562D0`):**
  - `mode` (`ram + 0x1F34`, `s32`), hub selection `bss_10` (`ram + 0x2030`, `s32`), Yes/No confirm flags `bss_5`/`bss_6`, sub-cursors `bss_14`/`bss_15`, BGM/SFX sliders (`mode = 2 / 4`).
- **Save File Select & 3D Keyboard (`mod_042_frontkeyboardgettiltlist`, `rom=0x01F5F0C8`):**
  - `menu_state` (`ram + 0x2FA0`, `u8`), `option_idx` (`ram + 0x2F5F`, `s8`), `confirm_yes` (`ram + 0x2FA2`, `s8`), `icons[6]` (`ram + 0x4F00`), 3D keyboard cursor `selected_key` (`ram + 0x2CB8`, `s32`, `0..40`).
- **Pause Podium (`mod_018`, `rom=0x01F2F9D8`) & Pause Controller (`mod_019`, `rom=0x01F39F30`):**
  - Supports both single-player 7-option podium + character switcher and multiplayer pause + Yes/No quit confirmation.
- **Universal Menu Fallback:** Covers remaining screens (`mod_009` World Map, `mod_058` Char Select, `mod_057` Rare Intro, `mod_059` Credits, weapons/tribal/inventory/ship screens) with `LMB = A` (+ `Start` on splash/credits), `RMB = B`, and wheel up/down navigation.

---

## 5. Authoritative Gameplay vs. Menu Mouse Capture Gate & Transition Hygiene

Determining **when raw relative mouse capture is needed for gameplay vs. when a free cursor is needed for menus** must combine a pure Host Gate and a multi-signal Engine Gate (verified in `007 TWINE` `controls.c` / `main.cpp` / `twine_libultra_shims.cpp`):

1. **Host Capture Predicate (`Controls_ShouldCaptureRelativeMouse`):**
   Capture `SDL_SetRelativeMouseMode(SDL_TRUE)` **only** when ALL 5 conditions hold:
   - `profile == MOUSE_KEYBOARD` (or another mouse-aim profile)
   - `!overlay_open` (`F1` / `F12` overlays closed)
   - `window_focused` (`(SDL_GetWindowFlags(win) & SDL_WINDOW_INPUT_FOCUS) && !(SDL_WINDOW_MINIMIZED)`)
   - `in_fps_gameplay == true`
   - `in_any_menu == false`
2. **Multi-Signal Engine Classifier (`refresh_game_mode_flags`):**
   - `in_any_menu` is true if **any** active menu signal holds: menu controller pointer valid (`menu_ctrl`), active menu actor pointer valid (`menu_actor`, covering boot/title/credits/confirm dialogs), or explicit menu/pause mode byte nonzero.
   - `in_fps_gameplay` is true **only** if `!in_any_menu` AND `game_mode == INGAME` AND `!demo_mode` AND `!cutscene_busy` AND `input_ready != 0` AND player actor is valid, alive (`lifecycle == 1`), has valid player state, and lacks cutscene-camera lock flags (e.g., `ACTOR_FLAG_CUTSCENE_TRACK = 0x40000`).
3. **Transition Hygiene & Feed Sync:**
   - **Menu -> Gameplay:** Call `FlushMouseDelta()` to drop stale cursor movement; latch `suppress_fire_until_release` / `suppress_aim_until_release` from current `LMB`/`RMB` state so clicking `"Resume"` never fires a shot on frame 1.
   - **Gameplay -> Menu:** Release `SDL_SetRelativeMouseMode(SDL_FALSE)`, call `SDL_GetMouseState` -> `FeedMousePosition` so UI coordinates match the actual cursor immediately, reset hover motion baseline so initial selection stays untouched until `> 0.75` virtual px of real movement, and wake the cursor timer.
   - **Cutscene Accidental-Skip Guard (`007 TWINE`):** Never inject `START`/`A` clicks on a negated `!in_fps && !in_menu` condition — mid-level cutscenes also satisfy `!in_fps && !in_menu`, so clicking aborts cutscenes (e.g. TWINE stat slot `0x23` calling `Cutscene_AbortPlayback()`). Gate synthetic click-to-advance strictly on explicit positive states (opening splashes/title/credits and attract-mode `in_demo && !in_menu` edges), apply a brief cutscene-entry skip grace window (~0.5s), and avoid waking the idle cursor when entering a cutscene from gameplay.
   - **Click Event Coordinate Feed:** Always pass `(ev.button.x, ev.button.y)` through `WindowToVirtualUI` on `SDL_MOUSEBUTTONDOWN` as well as `SDL_MOUSEMOTION`.

---

## 6. 007 TWINE Menu Map & Verified Oracle Findings (`twine_libultra_shims.cpp`)

- **Truth-Oracle Flags (`StageMenu_DispatchSelection` & `StageMenu_UpdateCursorOverlay` in `recomp/generated/funcs_9.c`):**
  - Selectable item mask: `entry->style_flags & 0x0080u` (NOT `0x04` — Main Menu buttons use `0x0880`/`0x0C80`).
  - Horizontal alignment: `entry->style_flags & 0x0020u` = centered, `entry->style_flags & 0x0040u` = right-aligned, else left-aligned.
  - Text overlays (`(entry->layout_flags & 0x80u) == 0u`) keep `ov->width = 0`: measure glyph advances dynamically from `gFont_GetGlyphTable_Block_1..5` (`0x800B5A98`, stride `0x14`) and `line_height` at `glyphs + 0x148`.
- **Full Visual/Nav State Sync & Same-Frame Click Safety:**
  - On hover selection change (`cur_idx != hit_idx`), restore `old_entry->nav_targets[0..3]` from `0x801002E6..0x801002E9`, back up `hit_entry->nav_targets`, restore old text RGB (`0x80102EBC` cyan or `gCamera_HudTextColorTable` `0x800BD640`) and set hovered text RGB (`0x80102EC0` black on yellow bar), preserving alpha (`ov + 0x13`).
  - Only set `ctrl->selection_changed` (`+0x2E`) when `!accept_click`, because `StageMenu_HandleNavigationInput` returns early if `selection_changed != 0`.
  - Track injected digital menu slots (`0x1E`, `0x1F`, `0x21`, `0x24`, `0x25`, `0x26`, `0x2A`) in a clean per-tick bitmask and reset `ctrl->active_dir_button = 0x1D` (`+0x2A`) when injecting scroll wheel or option toggles.
  - **C-Button Scrollbars (`StageMenu_PopulateOptionList`):** Panes with `0x00AB`/`0x00AC` C-Up/C-Down arrows and `0x0004` thumb (`pos_y` = track top, `param_14` = track height) bind Right Stick Y -> `TWINE_N64_C_UP`/`C_DOWN` in Modern mode, route scroll wheel (+ carry-over) and arrow click-and-hold to `0x25`/`0x26` when `filter_mode != 1` (so tab-switching `0x1E`/`0x1F` is never triggered), and directly scrub `IndexedContainer` (`selected_idx`, `scroll_row`, `scroll_anim_y = 0`, `scroll_pos`) on scrollbar thumb/track click-and-drag.
  - Consume empty-space clicks cleanly when `selectable_count > 0` (`selectable_count == 0` advances modal prompts via `0x2A`).

---

## 7. Aggregate Controller Mirroring, 3D Preview Hitboxes & Transition Hygiene (`Armorines` Verified)

- **Aggregate-to-Port-0 Mirroring:** When a main menu reads an aggregate "any-controller" input struct (e.g., Armorines `gActorState_0073` at `0x800F7568`) whose confirm callback binds the active port by scanning per-port controller slots (`gActorState_0074[0..3]` at `0x800F77A0+`), mirror every injected button write (`CONFIRM`/`BACK`/directional repeat) into Port 0 as well.
- **3D Model Preview Widget Projection:** Menu engines with 3D model items (`item_type == 3`, e.g. Choose Character in Armorines) often pass `(0, 0)` dummy 2D bounds while positioning meshes via camera-relative offsets (`PreviewConfig.offset_0c`) and the menu viewport's RSP projection matrix (`viewport->proj_mtx_380`). Project those 3D offsets into virtual `[0..320] × [0..240]` screen bounds instead of relying on zeroed/top-left 2D layout boxes.
- **Minimum Target Floor & Transition Click Hygiene:** Give short non-slider labels (e.g., `"OK"`, `"YES"`, `"NO"`) a centered minimum clickable size of `36×16` virtual pixels (resolving overlaps by nearest center distance), discard stale pending clicks whenever the active menu pointer changes or enters `FADING_OUT`/`CLOSING`, and defer click consumption while `FADING_IN` until `ACTIVE`.
