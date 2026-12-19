---
id: golem-f1-overlay
title: Golem Overlay
category: UX Standard
platforms: n64, ps1, ps2
genre: Prerequisite
donor_game: 007 The World Is Not Enough
donor_port_rel: pc port/007 The World Is Not Enough
summary: Shared modern Dear ImGui F1 overlay shell, theme studio, controller visualizer, visual save-state grid, mods A->Z UI, and standalone game-free preview sandbox.
tags: ux, overlay, f1, imgui, theme, gamepad, mods, savestates, universal
---

# Golem Overlay

Reusable Dear ImGui F1 Settings, HUD overlays, and F12 Bug Report UI located in `toolchain/bundled/golem-overlay/`, paired with a standalone live preview app (`GolemOverlayPreview.exe`) that runs without any game or ROM.

> **Source & Reference Implementation:**
> - Shared library + preview sandbox: `toolchain/bundled/golem-overlay/`
> - Standalone executable: `toolchain/bundled/golem-overlay/out/GolemOverlayPreview.exe`
> - Flagship port integration: `pc port/007 The World Is Not Enough/CMakeLists.txt` & `port/overlay/overlay.cpp`

---

## Blueprint Checklist

- **Instant Quick Menu:** Press `F1` on keyboard or `Select + Start` on any controller to pause gameplay and audio, with full-width one-click access to **Continue**, **Save State**, **Load State**, **Reset** (`GOLEM_ACT_RESET_PORT`), and **Quit** (`GOLEM_ACT_QUIT_PORT`).
- **Up ↔ Down List Wrap-Around Navigation:** Pressing `Up` on the first item wraps smoothly to the bottom item (and `Down` on the last item wraps back to the top) across **both** the Sidebar (`Quick Menu` ↔ `Debug` via `ImGui::NavMoveRequestTryWrapping(..., ImGuiNavMoveFlags_LoopY)`) **and** the Content Pane (`Continue` ↔ `Quit` on Quick Menu plus every Settings page, including tall scrollable multi-card pages via automatic scroll-edge jump + forwarded `LoopY` request) using D-Pad, Left Stick, or keyboard arrow keys.
- **Big-Screen Readable Scaling:** Menus and text automatically scale cleanly across 720p, 1080p, 1200p, 1440p, and 4K displays (`eff_h / 580.0f` over a 16:9 / 16:10 box) so everything stays crisp and spacious on handhelds, monitors, and TVs, with all 9 Sidebar tabs visible at once (zero Sidebar scrollbar).
- **Live Field of View (FOV) Slider (Mandatory on 3D Ports):** `Display -> Screen & View` always exposes a live **Field of View** slider (`d.has_fov = true`, never disabled on 3D games) with optional horizontal FOV readout (`d.show_hfov_calc = true`), `GOLEM_ACT_VIDEO_CHANGED` live-apply signaling, and persistence under `display.fov` in `settings.json`. N64 ports use vertical FOV (`45..90 deg`, default `60°`); PS2 ports use horizontal FOV (`70..120 deg`, default `80°`).
- **Visual Save States & Live HUD:** Browse save slots with game thumbnails, toggle fast-forward pills and notifications, and manage local folders through native file pickers.
- **Smart Controls, Shared Game Controls Table & Camera Look Parity:** `Controls` opens directly to `Camera & Look` (with **Invert Camera X**, **Invert Camera Y**, **Right Stick Sensitivity**, and **Mouse Sensitivity** at the top), followed by the unified 3-way `Modern | Classic | Custom` mode switch, side-by-side **Game Controls** click-to-rebind table (`GolemActionBindingRow` for Keyboard & Mouse and Controller with right-click clear and `Esc` cancel), live controller visualizer, collapsible `Raw Console Button Remapping (Custom Mode)` drawer (non-scrolling table for smooth D-Pad traversal), and A-to-Z mods load order. `Overlay & Appearance` (Pause Game While Menu Is Open, Theme Preset, Menu Scale, Theme Studio) lives under `System`.
- **Automatic Redesigned Golem App & Window Icon:** Shared Miniatures Art Style `assets/golem.ico` + `assets/golem_app_icon.rc` (resource ID `101`) compiled automatically by `golem-overlay/CMakeLists.txt` via `windres.exe` and linked as an `INTERFACE` object into every Windows PC port executable, paired with automatic `WM_SETICON` (`ICON_BIG` / `ICON_SMALL`) stamping on process windows at init and runtime so every `.exe`, title bar, and taskbar uses the current Golem icon with zero per-port setup.
- **Developer-Only Bug Reporting:** When launched from Kiln or a wireless/wired Golem developer connection (`GOLEM_BUG_REPORT_ENABLED=1`), press `F12` (or use the overlay Debug tab) to capture a fresh gameplay screenshot and bundle diagnostics into a ready-to-share zip archive; ordinary player launches keep bug reporting hidden.
- **Filtered Single-Controller Two-Pane Navigation & Clean Focus Ring:** Distinct Sidebar vs. Center Menu contrast with a vertical divider and active-pane top accent bar; Sidebar holds strictly the 9 navigation tabs; `GolemOverlay_PollGamepadNav` replaces ImGui's `AutoAll` mode to pick one best controller (preferring Steam Virtual Gamepad / Steam Deck / XInput while skipping gyro/IMU/touchpad/sensor devices), applies a `NavStickFilter` (18000 engage / 10500 release hysteresis, axis-dominance gating, 85 ms opposite-axis snapback guard), and guards menu open with digital-only quiet-until-release (350 ms cap); `GolemUI::SliderFloat`, `SliderInt`, `ComboRow`, `BeginDrawer`/`EndDrawer`, `SegmentedControl`, and `ToggleSwitch` support D-Pad/Left Stick `Left`/`Right` adjustment via `SetKeyOwner` without bouncing focus back to Sidebar; `Right`/`A` enters the Center Menu and `Left`/`B` returns to the Sidebar cleanly (`GolemOverlay_NotifyFocusedItemConsumesLeft` guards multi-column rows); standard `ImGuiCol_NavCursor` (`#38BDF8`) paired with `GolemUI::DrawFocusHighlightRect` eliminates any drifted highlight box.

---

## 1. Launching & Styling Outside of a Game

Click **Preview Golem Menu** directly on the **Golem Overlay** blueprint inside Kiln, or run the standalone preview sandbox directly — no retail ROM, ISO, or game build required:

```powershell
& "R:\Golem and Kiln\Kiln\toolchain\bundled\golem-overlay\out\GolemOverlayPreview.exe"
```

### Sandbox Controls
- **`F1`**: Toggle the F1 Settings overlay (or pop-out window).
- **`F2`**: Hide/show the top preview harness bar (to test N64 / PS2 / PS1 presets, Overlay vs. Pop-Out Window mode, toasts, and shader compilation banners).
- **`F3`**: Open **Golem Theme Studio** (live preset switching, custom RGB accent picker, UI scale, corner rounding, density, panel alpha, backdrop dim, and **Copy Theme Snippet**).
- **`F8`**: Toggle simulated Fast-Forward (`>> 3.0x` pill).
- **`F12`**: Open the F12 Bug Report modal with live screenshot preview and `.zip` budget progress bar.
- **`--screenshot-dir <dir>`**: Headlessly captures PNG screenshots of all major views (`00_quick_menu.png` .. `08_system_appearance.png`) and exits cleanly.
- **`--test-wrap`**: Headlessly verifies Up↔Down wrap-around navigation on Quick Menu, Sidebar, Display, Controls, and Gamepad D-Pad plus embedded PE resource icon `101`, exiting `0` on pass.

To rebuild the sandbox after editing `toolchain/bundled/golem-overlay/src/*`:

```powershell
Set-Location "R:\Golem and Kiln\Kiln\toolchain\bundled\golem-overlay"
& "..\..\shared\cmake\bin\cmake.exe" --preset windows-clang-release
& "..\..\shared\cmake\bin\cmake.exe" --build --preset windows-clang-release
```

---

## 2. Integrating into a PC Port (N64 / PS1 / PS2)

### A. CMake Integration (ImGui Symbol Deduplication)
> **IMPORTANT:** On N64 ports linking `rt64.a`, core Dear ImGui (`imgui.cpp`, `imgui_draw.cpp`, `imgui_tables.cpp`, `imgui_widgets.cpp`) is already compiled into `rt64.a`. Always set `GOLEM_OVERLAY_BUILD_IMGUI OFF` when linking `rt64.a` or an existing `imgui` target so there are zero duplicate ImGui symbols.

```cmake
set(GOLEM_OVERLAY_BUILD_IMGUI OFF CACHE BOOL "" FORCE)
set(GOLEM_OVERLAY_BUILD_PREVIEW OFF CACHE BOOL "" FORCE)
set(GOLEM_IMGUI_DIR "${TWINE_RT64_DIR}/src/contrib/imgui" CACHE PATH "" FORCE)
set(GOLEM_SDL2_ROOT "${TWINE_SDL2_ROOT}" CACHE PATH "" FORCE)
add_subdirectory("${TWINE_TOOLCHAIN_DIR}/bundled/golem-overlay" "${CMAKE_CURRENT_BINARY_DIR}/golem_overlay")

target_link_libraries(YourPort PRIVATE golem_overlay)
```

If a standalone port does not already build Dear ImGui, set `GOLEM_OVERLAY_BUILD_IMGUI ON` instead.

### B. Runtime Binding Pattern
1. **Init Context & Resolution-Independent ~3x Big-Screen Scaling:** Call `GolemOverlay_InitContext(&fonts, state.theme, sdl_window);` once after `ImGui::CreateContext()` (before `ImGui_ImplSDLRenderer2_Init` or `ImGui_ImplVulkan_Init`). Enable `ImGuiConfigFlags_NavEnableKeyboard | ImGuiConfigFlags_NavEnableGamepad`.
   - Use `GolemOverlay_GetRecommendedWindowSize(main_window, is_bug_report, &w, &h)` when sizing secondary/pop-out overlay windows so the window scales proportionally to the active monitor (720p..4K).
   - Call `GolemOverlay_SyncScaleForSize(state.theme, ref_w, ref_h, docked_fill_viewport)` **before `ImGui::NewFrame()`** every frame so text and widgets stay at a constant ~3x big-screen physical proportion regardless of display/render resolution (`1440p` -> ~48px crisp Segoe UI, `1080p` -> ~36px, `4K` -> ~72px, `720p` -> ~24px) via ImGui dynamic TrueType rasterization.
2. **Quick Menu Tab 0 & `Select + Start` Chord:** The first tab (`GolemOverlayTab::QuickMenu`) is selected by default when opening the overlay via **`F1`** or **`Select + Start`** on any connected controller. It exposes full-width handheld-navigable actions (**Continue**, **Save State**, **Load State**, **Reset** [`GOLEM_ACT_RESET_PORT` — relaunches the PC port from boot], **Quit** [`GOLEM_ACT_QUIT_PORT` — exits cleanly without closing Golem]). Developer bug reporting (`F12` / `Report Bug... (F12)` in the Debug tab) is gated behind `GolemOverlay_IsBugReportingEnabled()` (`GOLEM_BUG_REPORT_ENABLED=1`), so ordinary non-dev players never see or trigger bug-report UI.
3. **Sync & Render (plus Optional Custom Page Hooks):** Populate `GolemOverlayState` (`host`, `display`, `audio`, `controls`, `hotkeys`, `saves`, `mods`, `system`, `debug`, `bug_report`, `hud`) — keeping `display.has_fov = true` and persisting `display.fov` on every 3D port (N64: `45..90°` vertical default `60°`, `show_hfov_calc = true`; PS2: `70..120°` horizontal default `80°`) — or provide `custom_page_draw` callbacks wrapped in `GolemUI::BeginCard` / `EndCard` on ports with specialized pages (e.g., PS2 ports) — and call:
   - `GolemOverlay_RenderMain(state, docked_fill_viewport, SDL_GetTicks())`
   - `GolemOverlay_RenderBugReportModal(state, docked_fill_viewport)`
   - `GolemOverlay_RenderHudOverlays(state, SDL_GetTicks(), overlay_open)` (when rendering in-game)
4. **Renderer-Agnostic Thumbnails:** Pass `SDL_Texture*` (SDLRenderer2) or `VkDescriptorSet` (Vulkan) cast to `uint64_t` in `GolemSaveSlot::thumb_tex_id` and `GolemBugReportState::shot_thumb_tex_id`.
5. **Native File Picker & Folders:** Use `GolemDialog_OpenFile(...)` and `GolemDialog_OpenFolder(...)` from `golem_overlay/golem_platform_dialogs.h` for `System -> Browse...` and `Open userdata/ / memcard/ / mods/`.
6. **Smart Control Filter Wiring (`GolemControlsState`):** Set `smart_filter_enabled = true`, bind `classic_controls` (default `false`), `custom_controls` (default `false`), `active_mode_label` (`"Modern"`, `"Classic"`, `"MKB"`, or `"Custom"`), `on_classic_changed`, `on_custom_changed`, and per-game `mkb_mapping_bullets` + MKB/Modern sensitivity & invert toggles. When `smart_filter_enabled` is true, `F1 -> Controls` renders the live Smart Filter banner + `Classic Controls` toggle + `Use Custom Bindings` override instead of a manual profile dropdown.
7. **Default Pause While Open (`pause_while_open` / `pause_when_open` = `true`):** Opening `F1` pauses the emulation loop (`ultramodern::set_paused(true)` on N64, `port_overlay_paused()` on PS2) and pauses/silences audio (`*Audio_SetPaused(true)` / `port_overlay_paused()` in PS2 `device_callback`), while bypassing pause during `--smoke-seconds` automated runs and always unpausing before `ultramodern::quit()`.
8. **Filtered Single-Controller Navigation, Wrap-Around & Toggle Bounce Prevention:**
   - Switch `ImGui_ImplSDL2_SetGamepadMode(ImGui_ImplSDL2_GamepadMode_Manual, nullptr, 0)` right after every `ImGui_ImplSDL2_Init*` context init and call `GolemOverlay_PollGamepadNav(now_ms, suppress_input)` once per frame (paired with `GolemOverlay_ResetGamepadNav(true, now_ms)` on overlay open and `GolemOverlay_ShutdownGamepadNav()` on teardown). This avoids duplicate inputs from Steam Input / secondary HID/gyro devices and enforces `NavStickFilter` (`18000`/`10500` hysteresis, axis dominance, 85 ms opposite-axis snapback guard).
   - Set `SDL_SetHint(SDL_HINT_MOUSE_TOUCH_EVENTS, "0")` in SDL initialization and strictly isolate `SDL_PollEvent` forwarding by checking the SDL window ID against the overlay window ID (instead of unguarded `ev.window.windowID`).
   - All cards (including `Mods` `ReloadBanner`) use `ImGuiChildFlags_NavFlattened` (and rebind tables omit `ImGuiTableFlags_ScrollY`) so D-pad/Left Stick navigates smoothly between widgets, `ImGuiCol_NavCursor` highlights standard controls cleanly without drifted rectangles, and custom `GolemUI` widgets (`ToggleSwitch`, `SegmentedControl`, `SliderFloat`, `SliderInt`, `ComboRow`, `BeginDrawer`) lock D-Pad Left/Right using `ImGui::SetKeyOwner`.
   - `Up`/`Down` in the Sidebar live-switches tabs while keeping Sidebar focus and wraps `Quick Menu` ↔ `Debug`; `Up`/`Down` in the Content Pane wraps top ↔ bottom across `NavFlattened` cards (with automatic scroll-to-edge pre-jump for tall scrollable pages); `Right`/`A` enters the Center Menu; `Left`/`B` returns from Center Menu to Sidebar (and `B` from Sidebar or Quick Menu goes back to Quick Menu / closes the overlay), with `s_quiet_until_release` (350 ms cap) bounce guard on open and a 240 ms post-close gamepad absorb.
9. **Automatic Golem App & Window Icon:**
   - `toolchain/bundled/golem-overlay/CMakeLists.txt` compiles `assets/golem_app_icon.rc` (`101 ICON "golem.ico"`) with `windres.exe` directly into `golem_app_icon.obj` and attaches it via `target_sources(golem_overlay INTERFACE ...)` on `WIN32`. Every PC port linking `golem_overlay` receives the redesigned Miniatures Art Style Golem icon automatically, and `apply_exe_icon_to_process_windows()` stamps `WM_SETICON` (`ICON_BIG` / `ICON_SMALL`) on all top-level process windows during init, overlay rendering, and HUD rendering.
