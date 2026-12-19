---
id: universal-menu-mouse-ux
title: Mouse Menus
category: UX Standard
platforms: n64, ps1, ps2, pc
genre: Prerequisite
donor_game: 007 The World Is Not Enough
donor_port_rel: pc port/007 The World Is Not Enough
summary: Mandatory built-in standard for every Golem PC port — point-and-click menus, auto-hiding retro cursor, and click/key intro skips.
tags: ux, menu, mouse, cursor, capture, gameplay-detection, intro-skip, universal
---

# Mouse Menus

> **Built-In Standard (Auto-Included):** This capability is a **mandatory baseline requirement** automatically built into every Golem PC port (`N64`, `PS1`, `PS2`, `PC`). It is kept here as the authoritative implementation spec and for retrofitting older ports.

Point-and-click menu controls, retro mouse cursor, and click-to-skip intros across native PC ports so menus feel natural on desktop without getting in the way of gameplay or controllers.

> **Reference Implementations:**
> - Standard codex: `agent_docs/extras/codex/n64/300_microcodes_and_porting/303_GOLEM_MENU_MOUSE_UX_STANDARD.md`
> - **007 TWINE:** `pc port/007 The World Is Not Enough/port/main.cpp`, `port/input/controls.c`, `port/cursor.cpp`
> - **Jet Force Gemini:** `pc port/Jet Force Gemini (U) [!]/port/menu_mouse.cpp`, `port/cursor.cpp`

---

## Blueprint Checklist

- **Point & Click Menus:** Hover over menu items with the mouse to highlight them, left-click to select, right-click to go back, and scroll the wheel to step through lists.
- **Secondary-Axis / C-Button Scrollbars:** Text and list scroll panes (Objectives, Briefings, Dossiers, Cinematics, Manuals) often bind scrolling to secondary console buttons (`C-Up`/`C-Down`, `L2`/`R2`, or triggers) instead of D-Pad Up/Down (which may switch tabs). Wire all three for every such pane: **Right Stick Y** in Modern controller profiles (without leaking `C-Left`/`C-Right`), **mouse scroll wheel** routed to the pane's actual scroll input slots (`filter_mode`-aware), and **mouse click-and-drag on the scrollbar thumb/track** (plus click-and-hold on scroll arrows).
- **Works With Any Control Style:** Menu mouse controls stay active whether you play with Retro N64, Twin Stick, Mouse & Keyboard, or a custom layout.
- **Clean Retro Cursor:** Defaults every port to the canonical **N64 `12×19` retro pixel arrow** in menus and overlays (auto-hiding after 1 second of stillness or when switching to keyboard/controller), with a clean console-specific or game-specific image replacement slot for future custom cursors (currently only *King's Field IV* uses a custom cursor).
- **Click Through Intros & Logos:** Left-click or press any key/button to breeze past opening logos, Press Start screens, and credits without breaking menus.
- **Smart Mouse Lock:** Keeps the mouse free for menus and overlays, and cleanly locks it back into the game the moment gameplay starts.

---

## 1. Determining When the Mouse Is Needed for Gameplay vs. Menus (5-Layer Gate)

Never drive relative mouse capture from a single naive boolean like `paused == 0` or `menu_ctrl == 0`. Cutscenes, attract/demo loops, legal splashes, fade-out transitions, dead/unspawned players, unfocused/alt-tabbed windows, and `F1`/`F12` overlays all look "unpaused" to a naive check while actually needing either a free OS cursor or zero camera motion.

### A. Pure Host Predicate (`Controls_ShouldCaptureRelativeMouse`)
Unit-testable predicate called once per SDL frame in `main.cpp`:
```c
bool Controls_ShouldCaptureRelativeMouse(
    ControlProfile profile,
    bool overlay_open,      /* F1 Settings or F12 Bug Report open */
    bool window_focused,    /* (SDL_GetWindowFlags(win) & SDL_WINDOW_INPUT_FOCUS) && !(MINIMIZED) */
    bool in_fps_gameplay,   /* Engine says player is actively controlling camera */
    bool in_any_menu)       /* Any menu controller, menu actor, or menu flag is active */
{
    return (profile == PROFILE_MOUSE_KEYBOARD)
        && !overlay_open
        && window_focused
        && in_fps_gameplay
        && !in_any_menu;
}
```
Notice how `window_focused` automatically frees the mouse cursor the moment the user alt-tabs, clicks a second monitor, or minimizes the window, and recaptures the instant focus returns in active gameplay!

### B. Multi-Signal Engine Gameplay vs. Menu Classifier (`refresh_game_mode_flags`)
Recompute both flags every frame on the recomp thread from **multiple independent engine signals**:
1. **`in_any_menu` is `true` if ANY menu signal is active:**
   - Active menu controller pointer is valid RDRAM (`menu_ctrl` in `[0x80000000, 0x80800000)`)
   - Active menu actor/state-machine pointer is valid RDRAM (`menu_actor`, covering boot logos, title, credits, confirm modals)
   - Any explicit engine menu/pause boolean (`menu_active != 0`, `pause_mode != 0`, front-end screen active)
   - Engine state enum is on a non-HUD menu screen (e.g. JFG `front_mode != 16`).
2. **`in_fps_gameplay` is `true` ONLY when ALL gameplay signals pass:**
   - `!in_any_menu`
   - `game_mode == INGAME` (`1` in TWINE — not `BOOT_MENU`, `CUTSCENE_PLAY`, `FADE_STEP`, `STAGE_LOAD`, `DEATH_FADE_IN`, `PAUSE_ENTER`)
   - `!demo_mode` (attract/AI demo playback is NOT active)
   - `!cutscene_busy` (cutscene / movie / camera-pan flags clear)
   - `input_ready != 0` (stage/player input polling enabled)
   - Active `player_actor` is valid RDRAM, alive (`lifecycle == 1`), has a valid `player_state` pointer, and does NOT carry a cutscene-control bit (e.g. TWINE `(actor->flags & ACTOR_FLAG_CUTSCENE_TRACK /* 0x40000 */) == 0`).

### C. Transition Hygiene (Menu <-> Gameplay Handoffs)
Whenever `in_fps_gameplay` or `want_relative` flips state:
- **Menu/Overlay/Unfocused -> Active Gameplay (`false -> true`):**
  1. **Flush Stale Relative Deltas (`FlushMouseDelta`):** Clear accumulated `mouse_dx` / `mouse_dy` immediately so OS cursor motion across menus or alt-tab never jerks the camera on frame 1.
  2. **Click-Through Fire/Aim Release Latch:** Snapshot `mouse_lmb_held` / `mouse_rmb_held` at the moment gameplay resumes (`g_suppress_fire_until_release`, `g_suppress_aim_until_release`), suppressing `fire_held` / `aim_held` until the player physically releases the mouse button they used to click `"Resume Game"` or `"Start Mission"`.
  3. Force `SDL_ShowCursor(SDL_DISABLE)`.
- **Gameplay -> Menu/Overlay/Unfocused (`true -> false`):**
  1. Call `SDL_SetRelativeMouseMode(SDL_FALSE)` immediately.
  2. Query `SDL_GetMouseState(&mx, &my)` and `SDL_GetWindowSize(win, &ww, &wh)` and call `FeedMousePosition(mx, my, ww, wh)` so virtual coordinates are accurate before the next motion event.
  3. Reset hover motion baseline (`g_prev_menu_mouse_x = -1000.0f`) so the first frame in the menu waits for real pointer movement (`>= 0.75` virtual px) instead of snapping hover away from the menu's default focused item.
  4. Wake cursor idle timer (`Cursor_NoteActivity()`).

---

## 2. Centered 4:3 Projection & Click Coordinate Sync

RT64/N64/PS2 ports keep 2D menus inside the centered `4:3` region even in `16:9`/`21:9` widescreen:
- **Always call `SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2)` before `SDL_Init`** on Windows (`user32.dll`, fallback `SetProcessDPIAware()`) so window pixel sizes and OS cursor coordinates share 1:1 physical scaling.
- **Feed coordinates on BOTH `SDL_MOUSEMOTION` and `SDL_MOUSEBUTTONDOWN`:** Never rely only on `SDL_MOUSEMOTION` to update cursor coordinates; clicking right after alt-tab or clicking without moving must project `(ev.button.x, ev.button.y)` via `WindowToVirtualUI` BEFORE setting `menu_accept_edge` / `menu_back_edge`.
- **`WindowToVirtualUI` math (`320x240` base):**
  - If `aspect > 4/3 + 0.001`: `box_w = fh * (4/3)`, `box_x = (fw - box_w) * 0.5`, `vx = ((mx - box_x) / box_w) * 320`, `vy = (my / fh) * 240`.
  - If `aspect < 4/3 - 0.001`: `box_h = fw / (4/3)`, `box_y = (fh - box_h) * 0.5`, `vx = (mx / fw) * 320`, `vy = ((my - box_y) / box_h) * 240`.
  - Pixels in wide side pillarboxes produce `vx < 0` or `vx > 320`, while `(160, 120)` is always exact center.

---

## 3. Common Menu-Hover Traps & Fixes (Verified Against 007 TWINE Truth Oracle)

When a game's menu hover/click "isn't applying", check these 13 exact failure modes we uncovered and fixed across `007 The World Is Not Enough` and `Armorines`:

1. **Wrong Selectable Bitmask / Flag Guess:**
   - *Trap:* Checking unverified `style_flags` bits (e.g. `0x04` and rejecting `0x20`) rejected 100% of TWINE's Main Menu buttons (`Start Game = 0x0880`, `Load/Save Game = 0x0C80`, centered sub-menu buttons with `0x0020`).
   - *Fix:* Verify the engine's actual dispatch loop in `recomp/` or `decomp/` (`StageMenu_DispatchSelection` proved `style_flags & 0x0080` is the selectable bit!).
2. **Wrong Alignment Bits & Zeroed `overlay->width` / `height` on Text Nodes:**
   - *Trap:* Reading `layout_flags & 0x08/0x04` for alignment when `StageMenu_UpdateCursorOverlay` actually reads `style_flags & 0x0020` (center) and `style_flags & 0x0040` (right) — and assuming `overlay->width` is populated on text items when TWINE only populates `overlay->width` on sprites (`layout_flags & 0x80`) while measuring text widths/heights at draw time from `gFont_GetGlyphTable_Block_1..5` (`0x800B5A98`, glyph stride `5`, advance `+2`, line height `glyphs + 0x148`).
   - *Fix:* Mirror the engine's exact alignment flags and measure text dimensions directly from the game's glyph advance tables in RDRAM.
3. **Incomplete Visual & Nav-Backup State Sync on Hover:**
   - *Trap:* Changing only `cur_entry_idx` and `current_entry` without syncing `nav_backup` (`0x801002E6`) and swapping old/new overlay text RGBs (`0x80102EBC` cyan <-> `0x80102EC0` black on yellow bar, or `gCamera_HudTextColorTable` at `0x800BD640`) leaves text/nav colors out of sync, while setting `ctrl->selection_changed = 1` on a same-frame hover+click causes `StageMenu_HandleNavigationInput` to `return` early before handling `0x2A` confirm!
   - *Fix:* Sync `nav_backup` and RGB colors identically to `StageMenu_DispatchSelection`, keep `selection_changed = 0` when `accept_click` is true on that frame, and trigger before `StageMenu_UpdateCursorOverlay` so the highlight bar snaps immediately.
4. **Menu Stat-Slot Contamination / Repeat Lockout:**
   - *Trap:* Injecting digital slots (`0x2A`, `0x21`, `0x24`, `0x1E`, `0x1F`) without clearing them on the next tick, OR forgetting to reset `ctrl->active_dir_button = 0x1D` before `0x1E`/`0x1F`/`0x21` so `StageMenu_PollDirectionalInput` blocks wheel/click steps behind `repeat_delay`.
   - *Fix:* Record injected menu slots in a bitmask (`g_injected_menu_slots_mask`) and clear ONLY those injected slots at the start of the next menu tick; reset `active_dir_button = 0x1D` when injecting wheel/option-toggle steps.
5. **Gating Menu Mouse to Only `Mouse & Keyboard` Profile:**
   - *Trap:* Returning early from `mouse_menu_hover` when `Retro N64` or `Custom` is selected breaks GDDS 303's "zero configuration across all profiles" rule.
   - *Fix:* Latch `menu_accept_edge`, `menu_back_edge`, `menu_wheel_delta` and run menu hover/click/wheel across ALL active profiles.
6. **Resident Overlay Dispatch Rule (JFG `runlink` & Multi-Overlay Engines):**
   - Always dispatch active menu handlers by authoritative engine mode globals (`front_mode`, `pause_mode`) BEFORE resolving dynamically loaded overlay RAM bases, so stale resident overlays never shadow sub-screens.
7. **Unreachable / Dynamically Disabled Menu Rows (e.g., Blank-Label Expansion Pak Rows):**
   - *Trap:* Menus often contain entries whose `style_flags` still carry the selectable bit (`0x0080`), while the page's `on_enter` setup unlinks them from `nav_targets` and blanks their label (e.g., TWINE's Video Options row 5, which switches `Hi-Res Low/High` when unlocked or blanks `text_id = 3` and routes navigation directly past it). Scanning the raw `entries[]` array lets the mouse hover and toggle hidden/disabled rows!
   - *Fix:* Build a BFS reachability bitmask over `nav_targets[0..3]` starting from the active focused entry (including any backed-up nav bytes at `nav_backup`) before hit-testing, AND reject non-sprite entries with placeholder/empty strings (`text_id == 3 || text_len <= 0`).
8. **Cursor Flicker on Mouse Move from `SDL_GetTicks() | 1u` Unsigned Underflow:**
   - *Trap:* Writing `g_last_activity_ticks = SDL_GetTicks() | 1u` (or `last_mouse_activity_ticks = SDL_GetTicks() | 1u` in `port/overlay/overlay.cpp`, using `0` as a "no activity yet" sentinel) causes every **even** millisecond `T` to store `T + 1`. When `Cursor_Update()` or `mouse_idle_hidden()` runs during that same millisecond, unsigned `T - (T + 1)` underflows to `0xFFFFFFFFu >= kIdleHideMs`, hiding the cursor for single frames whenever moved. This affects **both** the SDL hardware cursor path (`port/cursor.cpp`) and the ImGui foreground cursor path (`port/overlay/overlay.cpp` `port_overlay_note_mouse_activity()` / `mouse_idle_hidden()`).
   - *Fix:* Track activity with a dedicated `bool g_has_activity` / `bool has_mouse_activity` flag alongside the raw `SDL_GetTicks()` timestamp (never bit-twiddle tick counts with `| 1u`), pad custom `SDL_CreateColorCursor` surfaces to square power-of-two sizes (`32x32` or `64x64`) so Windows WDDM/DWM keeps the hardware cursor plane active over Vulkan borderless fullscreen, and call `*_Cursor_Reapply()` (`SDL_SetCursor(g_cursor)` if visible) on `SDL_WINDOWEVENT_ENTER` and `SDL_WINDOWEVENT_FOCUS_GAINED`.
9. **Blanket `!in_fps && !in_menu` Mouse-to-START Injection Skips Cutscenes:**
   - *Trap:* Injecting held LMB as `N64_START | N64_A` whenever `!in_fps && !in_menu` catches cutscenes and fade transitions too. Holding or clicking LMB right before a mid-level cutscene trigger, or clicking during playback, generates a `START` rising edge (`Stats_GetCounterC(0, 0x23)` in TWINE) that triggers `Cutscene_AbortPlayback()` and fast-forwards straight past the cutscene to the next playable section.
   - *Fix:* Never gate synthetic `START`/`A` clicks on a negated `!in_fps && !in_menu` condition. Restrict non-menu click-to-advance strictly to explicit positive states (opening splashes/title/credits via `duration_ticks = 0` or native prompt edge, and attract-mode demos via `in_demo && !in_menu` edge detection), keep a brief cutscene-entry skip grace window (`~0.5s`) clearing slot `0x23` so carry-over `Start`/`Enter` presses cannot abort on frame 1, and avoid waking the idle cursor automatically when transitioning from FPS gameplay into a cutscene.
10. **Aggregate Controller Bindings, 3D Model Preview Widgets & Transition Click Hygiene (Verified in Armorines):**
   - **Aggregate-to-Port-0 Controller Mirroring:** Front-end menus can poll a combined "any controller" struct (e.g., `gActorState_0073` at `0x800F7568`), while item confirm callbacks (`MissionScript_InitSinglePlayerSession`) immediately scan individual controller slots (`gActorState_0074[0..3]` at `0x800F77A0+`) to bind Port 0. Writing `CONFIRM`/`BACK` only to the aggregate struct leaves Port 0 unbound and breaks downstream menus. Always mirror injected button bits from the aggregate controller struct into Port 0's per-port controller slot.
   - **3D Model / Custom-Draw Menu Widget Hitboxes:** 3D character/preview items (`item_type == 3`, `SWARM_MENU_ITEM_TYPE_MODEL` on Choose Character) often leave 2D `pos=(0,0)` / `(0,0)` layout metrics and render at camera-relative 3D offsets (`PreviewConfig.offset_0c`) projected through the menu viewport (`proj_mtx_380`). Project the 3D offset into virtual `320x240` viewport bounds using the active viewport & projection matrix so left/right/carousel 3D widgets have accurate on-screen hitboxes.
   - **Minimum Target Floor & Fade-In Click Hygiene:** Enforce a comfortable minimum clickable target floor (`>= 36x16` virtual px centered on the label) for tiny buttons like `"OK"`, `"YES"`, or `"NO"`. Discard pending clicks when transitioning onto a new menu instance or while a menu is `FADING_OUT`/`CLOSING`, and defer consuming fresh clicks during `FADING_IN` until the menu reaches `ACTIVE` state.
11. **Modal Confirmation Popups Bypassing Main Nav Handlers & Inverted `B=Yes` / `A=No` Mapping:**
   - *Trap:* Modal confirmation/alert popups (such as TWINE's Pause Menu `Restart Level?`, `Exit Mission?`, and Controller Pak prompts) often enter a separate menu state (`menu_actor->state == 0x18` -> `MenuPageGroup` / `Menu_TickSelectionList`) that NEVER calls the regular menu navigation hook, hide the main cursor highlight bar (`cursor_ov`), and swap `B`/`A` semantics (`B` = `Yes`, `A` = `No`). Blindly mapping RMB to `B` on these popups triggers destructive `Yes` actions!
   - *Fix:* Intercept active modal groups at the pre-tick frame input hook (clearing main menu click latches so nothing bleeds through), read each button's exact bound input slot (`stat_id`) and result value (`res`) from the modal entry table, bind RMB strictly to the `res == 0` Cancel/`No` entry (or single-button alert dismissal), union small adjacent `(B)`/`(A)` companion icon sprites (`<= 32x32`, excluding border frames) into the button hitboxes, apply a high-contrast gold hover color when `cursor_ov` is hidden, and wait `>= 2` modal ticks before accepting clicks.
12. **Stuck OS Cursor on SteamOS / Proton / Gamescope (Requiring Manual Off-Screen Drag):**
   - *Trap:* Under Wine/Proton + Gamescope, `SDL_ShowCursor(SDL_QUERY)` can report `SDL_DISABLE` even while XWayland/Wine still paints a stale desktop cursor, sub-pixel stick/emulated pointer drift (`<= 2px` Manhattan delta) repeatedly resets `kIdleHideMs`, and pressing controller buttons leaves the cursor lingering for a full second (or permanently if focus changes).
   - *Fix (Bulletproof Auto-Hide Standard):*
     1. Maintain a 1×1 fully transparent `SDL_Cursor` (`blank_cursor = SDL_CreateCursor(&z, &z, 1, 1, 0, 0)`) alongside the retro arrow.
     2. Whenever the cursor should be hidden (`!want_os_cursor` or `idle_hidden`), call **both** `SDL_SetCursor(blank_cursor)` and `SDL_ShowCursor(SDL_DISABLE)`, and re-assert them on `SDL_WINDOWEVENT_ENTER`, `SDL_WINDOWEVENT_FOCUS_GAINED`, and `SDL_WINDOWEVENT_RESTORED` (never trust `SDL_ShowCursor(SDL_QUERY)` alone to skip hiding).
     3. Expose `*_Cursor_HideNow()` and call it immediately on `SDL_CONTROLLERBUTTONDOWN` / `SDL_JOYBUTTONDOWN` / large stick movement (`> 12000`), as well as on startup when `GOLEM_GAMEPAD_MODE=1`.
     4. Require `abs(mx - last_mx) + abs(my - last_my) > 2 || btn != last_btn` when polling `SDL_GetMouseState` so synthetic 1–2 px jitter never wakes the cursor.
13. **Secondary-Axis / C-Button Scrollbars Unresponsive to Right Stick, Wheel, or Click-and-Drag (Verified in 007 TWINE):**
    - *Trap:* Menus like Objectives, Mission Briefing, Q-Branch, Dossier, and Cinematics use `StageMenu_PopulateOptionList` with scrollbar arrow sprites (`text_id = 0x00AB` C-Up, `0x00AC` C-Down) and a thumb bar (`text_id = 0x0004`, track top `entry->pos_y`, track height `entry->param_14`). When `filter_mode == 0` (e.g., Objectives/Briefing where `0x1E`/`0x1F` switch tabs!), the pane ignores D-Pad/Left-Stick Up/Down and polls **only** `C-Up` (`0x25`) / `C-Down` (`0x26`). In Modern twin-stick profiles that leave Right Stick unmapped on the N64 pad, players cannot scroll these panes with the Right Stick, and mouse wheel / thumb dragging fail if the port only injects `0x1E`/`0x1F` or ignores the `0x0004` thumb bar.
    - *Fix:*
      1. In Modern controller profiles, map Right Stick Y (`ry >= c_thresh` / `ry <= -c_thresh`) to `C-Up` / `C-Down` (never `C-Left` / `C-Right`) so secondary-button scrollbars respond natively to Right Stick without leaking horizontal C-buttons or affecting gameplay (where Modern FPS hooks own all stat slots).
      2. Route mouse scroll wheel (with multi-notch carry-over) to the pane's actual scroll input slots (`0x25`/`0x26` whenever `active_filter_mode != 1` or C-scroll arrows exist), and support click-and-hold repeat on the `0x00AB`/`0x00AC` scroll arrow sprites.
      3. Detect the scrollbar thumb (`text_id == 0x0004`, selecting the 2nd match when `lookup_mode != 0`), hit-test both thumb and track, and directly scrub the underlying container state (`IndexedContainer`: `selected_idx`, `scroll_row`, `scroll_anim_y = 0`, `scroll_pos`) while `LMB` is held — returning early during active drag so hover focus never fights the scrollbar.

---

## 4. Intro / Title / Credits Key-Filter & Cooldown Guardrails

1. **Intro Key Scancode Filter (`FeedIntroKey`):**
   On `SDL_KEYDOWN` when `!overlay_open && !is_capturing`:
   - Ignore `event.key.repeat != 0` and `scancode <= 0`.
   - Ignore modifiers (`SDL_SCANCODE_LCTRL` `224` .. `SDL_SCANCODE_RGUI` `231`).
   - Ignore Function keys (`F1..F12` `58..69` and `F13..F24` `104..115`) so `F1`, `F5`, `F8`, `F9`, `F11`, `F12` hotkeys never accidentally skip splashes.
2. **One Click = One Screen Segment:**
   Enforce a cooldown counter (`>= 6` ticks at 30 Hz or `>= 200 ms`) between accepted advances and advance via the native state machine (`duration_ticks = 0` or native prompt edge) so audio/FMV/heap cleanup always runs cleanly.

---

## 5. Standard Retro Cursor & Console/Game-Specific Overrides

Every Golem PC port across all consoles (`N64`, `PS1`, `PS2`, `PC`) ships a crisp retro cursor in menus and `F1`/`F12` overlays instead of leaving the raw OS cursor or an unstyled ImGui triangle.

### A. Universal Default Cursor (N64 `12×19` Retro Pixel Arrow)
Until dedicated console or game-specific art is commissioned, **every port defaults to the canonical N64 `12×19` retro pixel arrow** (`#` = opaque black outline `0xFF000000`, `.` = opaque white fill `0xFFFFFFFF`, ` ` = transparent `0x00000000`, hotspot `(0, 0)`):

```c
constexpr int kCursorGridW = 12;
constexpr int kCursorGridH = 19;
constexpr const char *kCursorBitmap[kCursorGridH] = {
    "#           ",
    "##          ",
    "#.#         ",
    "#..#        ",
    "#...#       ",
    "#....#      ",
    "#.....#     ",
    "#......#    ",
    "#.......#   ",
    "#........#  ",
    "#.........# ",
    "#..........#",
    "#......#####",
    "#...#..#    ",
    "#..# #..#   ",
    "#.#  #..#   ",
    "##    #..#  ",
    "      #..#  ",
    "       ##   ",
};
```

1. **SDL Hardware Cursor Path (`port/cursor.cpp` — N64 / SDL ports):**
   - Scale each grid cell by `block_px = (desktop_h > 1200) ? 3 : 2` (`24×38` at `<=1200p`, `36×57` at `>1200p`).
   - Pad into a square power-of-two RGBA32 surface (`32×32` if `w <= 32 && h <= 32`, else `64×64`) and create via `SDL_CreateColorCursor(surf, 0, 0)` so Windows WDDM/DWM keeps the hardware cursor plane active over Vulkan/D3D12 fullscreen.
   - Track pointer motion with an explicit `bool g_has_activity` flag + raw `SDL_GetTicks()` (auto-hiding after `1000 ms` of stillness or immediately on `*_Cursor_HideNow()` from gamepad input / `GOLEM_GAMEPAD_MODE=1`). Always keep a 1×1 transparent blank `SDL_Cursor` applied alongside `SDL_ShowCursor(SDL_DISABLE)` whenever hidden.
2. **ImGui Foreground Cursor Path (`port/overlay/cursor_tex.h` + `overlay.cpp` — PS2 / ImGui-overlay ports):**
   - Embed the canonical N64 arrow (`36×57` crisp `3×` nearest-neighbor RGBA32, `CURSOR_HOTSPOT_NORM_X = 0.0f`, `CURSOR_HOTSPOT_NORM_Y = 0.0f`) in `port/overlay/cursor_tex.h` (`cursor_tex_rgba`).
   - Track pointer motion with a dedicated `bool has_mouse_activity = false;` flag alongside the raw `Uint32 last_mouse_activity_ticks = SDL_GetTicks();` timestamp — **never** use `SDL_GetTicks() | 1u` or any bit-twiddled sentinel value (which underflows `(Uint32)(T - (T + 1))` to `0xFFFFFFFFu` on every even millisecond and makes the cursor flash while moving).
   - Upload into the ImGui font atlas custom rect (`ensure_custom_cursor_rect`), render via `draw_custom_cursor()` on `ImGui::GetForegroundDrawList()` while suppressing the OS cursor (`ImGui::SetMouseCursor(ImGuiMouseCursor_None)` + `SDL_ShowCursor(SDL_DISABLE)`), and auto-hide after `1000 ms` idle.

### B. Console-Specific & Game-Specific Cursor Replacements
- **Override Contract:** Future console themes (`PS1`, `PS2`, `PC`) or per-game custom cursors replace **only** `port/overlay/cursor_tex.h` (or the RGBA pixel table + hotspot in `port/cursor.cpp` / a mod override) with custom RGBA artwork and normalized hotspot `(CURSOR_HOTSPOT_NORM_X, CURSOR_HOTSPOT_NORM_Y)` while keeping all hit-testing, gameplay mouse capture, and 1-second idle-hide logic untouched.
- **Current Fleet Rule:** **Only *King's Field IV* ships a custom game-specific cursor (`92×162`)**; every other port MUST use the standard N64 `12×19` retro pixel arrow until dedicated per-console or per-game art is added.
