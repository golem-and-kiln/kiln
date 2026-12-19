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

- **Instant Quick Menu:** Press `F1` on keyboard or `Select + Start` on any controller to pause gameplay and audio, with one-click access to Continue, Save/Load State, Reset, and Quit.
- **Big-Screen Readable Scaling:** Menus and text automatically scale cleanly across 720p, 1080p, 1200p, 1440p, and 4K displays (`eff_h / 580.0f` over a 16:9 / 16:10 box) so everything stays crisp and spacious on handhelds, monitors, and TVs, with all 9 Sidebar tabs visible at once (zero Sidebar scrollbar).
- **Visual Save States & Live HUD:** Browse save slots with game thumbnails, toggle fast-forward pills and notifications, and manage local folders through native file pickers.
- **Smart Controls & Camera Look Parity:** `Controls` opens directly to `Camera & Look` (with **Invert Camera X**, **Invert Camera Y**, **Right Stick Sensitivity**, and **Mouse Sensitivity** at the top), followed by the unified 3-way `Modern | Classic | Custom` mode switch, live controller visualizer, collapsible `Rebind Keys & Buttons` drawer (non-scrolling table for smooth D-Pad traversal), and A-to-Z mods load order. `Overlay & Appearance` (Pause Game While Menu Is Open, Theme Preset, Menu Scale, Theme Studio) lives under `System`.
- **Developer-Only Bug Reporting:** When launched from Kiln or a wireless/wired Golem developer connection (`GOLEM_BUG_REPORT_ENABLED=1`), press `F12` (or use the overlay Debug tab) to capture a fresh gameplay screenshot and bundle diagnostics into a ready-to-share zip archive; ordinary player launches keep bug reporting hidden.
- **Full Two-Pane Gamepad Navigation & Clean Focus Ring:** Distinct Sidebar vs. Center Menu contrast with a vertical divider and active-pane top accent bar; Sidebar holds strictly the 9 navigation tabs; `GolemUI::SliderFloat`, `SliderInt`, `ComboRow`, `BeginDrawer`/`EndDrawer`, `SegmentedControl`, and `ToggleSwitch` support D-Pad/Left Stick `Left`/`Right` adjustment via `SetKeyOwner` without bouncing focus back to Sidebar; `Right`/`A` enters the Center Menu and `Left`/`B` returns to the Sidebar cleanly (`GolemOverlay_NotifyFocusedItemConsumesLeft` guards multi-column rows); standard `ImGuiCol_NavCursor` (`#38BDF8`) paired with `GolemUI::DrawFocusHighlightRect` eliminates any drifted highlight box.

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
3. **Sync & Render (plus Optional Custom Page Hooks):** Populate `GolemOverlayState` (`host`, `display`, `audio`, `controls`, `hotkeys`, `saves`, `mods`, `system`, `debug`, `bug_report`, `hud`) — or provide `custom_page_draw` callbacks wrapped in `GolemUI::BeginCard` / `EndCard` on ports with specialized pages (e.g., PS2 ports) — and call:
   - `GolemOverlay_RenderMain(state, docked_fill_viewport, SDL_GetTicks())`
   - `GolemOverlay_RenderBugReportModal(state, docked_fill_viewport)`
   - `GolemOverlay_RenderHudOverlays(state, SDL_GetTicks(), overlay_open)` (when rendering in-game)
4. **Renderer-Agnostic Thumbnails:** Pass `SDL_Texture*` (SDLRenderer2) or `VkDescriptorSet` (Vulkan) cast to `uint64_t` in `GolemSaveSlot::thumb_tex_id` and `GolemBugReportState::shot_thumb_tex_id`.
5. **Native File Picker & Folders:** Use `GolemDialog_OpenFile(...)` and `GolemDialog_OpenFolder(...)` from `golem_overlay/golem_platform_dialogs.h` for `System -> Browse...` and `Open userdata/ / memcard/ / mods/`.
6. **Smart Control Filter Wiring (`GolemControlsState`):** Set `smart_filter_enabled = true`, bind `classic_controls` (default `false`), `custom_controls` (default `false`), `active_mode_label` (`"Modern"`, `"Classic"`, `"MKB"`, or `"Custom"`), `on_classic_changed`, `on_custom_changed`, and per-game `mkb_mapping_bullets` + MKB/Modern sensitivity & invert toggles. When `smart_filter_enabled` is true, `F1 -> Controls` renders the live Smart Filter banner + `Classic Controls` toggle + `Use Custom Bindings` override instead of a manual profile dropdown.
7. **Default Pause While Open (`pause_while_open` / `pause_when_open` = `true`):** Opening `F1` pauses the emulation loop (`ultramodern::set_paused(true)` on N64, `port_overlay_paused()` on PS2) and pauses/silences audio (`*Audio_SetPaused(true)` / `port_overlay_paused()` in PS2 `device_callback`), while bypassing pause during `--smoke-seconds` automated runs and always unpausing before `ultramodern::quit()`.
8. **Controller Navigation & Toggle Bounce Prevention:**
   - Call `ImGui_ImplSDL2_SetGamepadMode(ImGui_ImplSDL2_GamepadMode_AutoAll)` right after every `ImGui_ImplSDL2_Init*` context init and forward `SDL_CONTROLLERDEVICEADDED` / `SDL_CONTROLLERDEVICEREMOVED` into `ImGui_ImplSDL2_ProcessEvent` so any connected/hotplugged gamepad navigates F1 menus while game input is suppressed.
   - Set `SDL_SetHint(SDL_HINT_MOUSE_TOUCH_EVENTS, "0")` in SDL initialization and strictly isolate `SDL_PollEvent` forwarding by checking the SDL window ID against the overlay window ID (instead of unguarded `ev.window.windowID`).
   - All cards use `ImGuiChildFlags_NavFlattened` (and rebind tables omit `ImGuiTableFlags_ScrollY`) so D-pad/Left Stick navigates smoothly between widgets, `ImGuiCol_NavCursor` highlights standard controls cleanly without drifted rectangles, and custom `GolemUI` widgets (`ToggleSwitch`, `SegmentedControl`, `SliderFloat`, `SliderInt`, `ComboRow`, `BeginDrawer`) lock D-Pad Left/Right using `ImGui::SetKeyOwner`.
   - `Up`/`Down` in the Sidebar live-switches tabs while keeping Sidebar focus; `Right`/`A` enters the Center Menu; `Left`/`B` returns from Center Menu to Sidebar (and `B` from Sidebar or Quick Menu goes back to Quick Menu / closes the overlay), with `pad_quiet` bounce guard on open and a 240 ms post-close gamepad absorb.
