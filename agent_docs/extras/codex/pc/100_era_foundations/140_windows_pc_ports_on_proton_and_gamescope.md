# 140 — Windows PC Ports on Proton & Gamescope Handhelds (Zero-Windows-Compromise Standard)

> **Scope:** Cross-game engineering standard for launching modded or decompiled Windows PC games inside Linux/SteamOS **Proton + Gamescope** (Steam Deck, Legion Go S) via **Golem**, **without forking for Linux** and **without breaking or removing any Windows desktop feature**.
>
> **Originating Evidence:** Far Cry 1 Sheesh! Mod (`golem_br-far_cry-crash-42646` on `v1.0.37` & `golem_br-far_cry-crash-34660` on `v1.0.39`) paired with `Golem` `0.1.53`–`0.1.54` (`src/Golem/Services/GameLauncherService.cs`) and `Golem.Sync` (`src/Golem.Sync/HandheldStorageManager.cs`).

---

## 1. Pre-Launch Display Resolution & Fullscreen Adaptation (Fixes Both 480p Defaults & Oversized Desktop Configs)

### Symptom
1. **Desktop-sized config (`> handheld panel`) pushed to handheld:** Game hangs on a black screen with high CPU/fan usage and is killed (`ExitCode=-9`), truncating the engine log right at device creation (e.g., CryEngine `Creating D3D device` at `log.txt:443`) **before mod DLLs even load**.
2. **Classic 2000s default config (`640x480` / `800x600` windowed):** Game boots in a tiny blurry box or lets the cursor escape the window under Gamescope XWayland, forcing every handheld user to dig through menus on every first launch.

### Root Cause
- Desktop PC configs routinely store `2560x1440` or `3840x2160` with `r_Fullscreen = "0"` (borderless windowed on desktop). When pushed directly to a `1920x1200` (Legion Go S) or `1280x800` (Steam Deck) Gamescope session, legacy DX9 `CreateDevice()` receives an oversized windowed swapchain larger than the virtual desktop before game hooks initialize.
- Conversely, unconfigured legacy PC games ship `640x480` or `800x600` defaults in `.cfg`/`.ini` files.
- Engine-specific secondary override files can also undo primary config edits if missed (e.g., CryEngine 1 loads `systemcfgoverride.cfg` immediately **after** `system.cfg`, where `r_Fullscreen = "0"` in `systemcfgoverride.cfg` re-disables fullscreen).
- Raw `/sys/class/drm/*/modes` on rotated handheld screens often reports the native panel portrait mode (`1200x1920` on Legion Go S, `800x1280` on Steam Deck) instead of landscape (`1920x1200`, `1280x800`).

### Exact Fix (Implemented in `Golem` — Zero Game Binary Fork)
1. **Detect Handheld Landscape Display Resolution Pre-Launch (`DetectLinuxDisplayResolution`):**
   - Query `xrandr --current` (`*` active mode, then `current WxH`) → fallback to `xdpyinfo` (`dimensions: WxH pixels`) → fallback to connected `/sys/class/drm/*/modes`.
   - Normalize portrait `(W < H)` modes to landscape `(H, W)` when running inside Gamescope (`GAMESCOPE_WAYLAND_DISPLAY` or `SteamDeck=1`) via `NormalizeHandheldDisplayResolution`.
2. **Rewrite Display Configs Pre-Launch for Proton (`PrepareProtonCryEngineDisplayConfigs` / `PatchCryEngineSystemCfgForProton`):**
   - Keep Windows desktop `.cfg`/`.ini` untouched in the Windows source/staging folder.
   - Immediately before launching under Proton, adapt all engine config files (for CryEngine 1: `system.cfg`, `systemcfgoverride.cfg`, `Profiles/system.cfg`, `Profiles/player/default_system.cfg`, and `User Data/Configs/system.cfg`) to `r_Fullscreen = "1"`, `r_VSync = "1"`, and the detected native display `r_Width` / `r_Height`.
   - Future PC engines (`Argon`, `Acknex`, UE, etc.) should follow this same launcher-side pre-launch config adaptation pattern for their `.ini`/`.cfg` display keys.
3. **Preserve Locally Adapted Configs Across Delta Updates (`HandheldStorageManager.IsMutableConfigPath`):**
   - Modifying `.cfg`/`.ini`/`.conf` on the handheld changes file size/SHA-256 relative to the Windows PC's `file_index.json`.
   - Treat small (`< 64 KB`) `.cfg`, `.ini`, `.conf` files as mutable local configs during delta sync (`IsMutableConfigPath`), so subsequent delta updates never throw `409 Conflict` when the handheld copy differs from the Windows build's copy.

---

## 2. Bundled Windows DXVK Isolation (Do NOT Use `WINEDLLOVERRIDES="d3d9=b"`)

### Symptom
- Black screen, broken swapchain presentation, `VK_ERROR_DEVICE_LOST`, or `D7VK`/OpenGL fallback errors when a Windows PC port bundles its own `d3d9.dll` (Windows DXVK) in `Bin32/` or next to `<Game>.exe`.

### Root Cause
- Windows desktop often needs a bundled DXVK `d3d9.dll` + `dxvk.conf` to fix legacy driver/Vulkan issues (`dxvk.enableDescriptorHeap = False` / `dxvk.enableDescriptorBuffer = False`).
- Proton already ships its own Gamescope-WSI-integrated DXVK (`n` override inside `syswow64`/`system32`). Letting the game load a Windows-targeted `d3d9.dll` from the executable folder bypasses Proton's WSI integration.
- **Trap:** Setting `WINEDLLOVERRIDES="d3d9=b"` does **not** select Proton's DXVK — in Proton, `b` (builtin) routes to Wine's slow OpenGL WineD3D!

### Exact Fix (`DisableBundledWindowsDxvkForProton` / `RestoreDisabledWindowsDxvk`)
1. Before launching under Proton, inspect `d3d9.dll`, `d3d10core.dll`, `d3d11.dll`, `dxgi.dll` in `exeDir` for `"DXVK"` / `"dxvk.conf"` ASCII markers.
2. Temporarily rename matching bundled Windows DXVK DLLs to `*.win_dxvk_disabled` so Proton cleanly uses its own native DXVK (`syswow64` `n`), while forwarding any bundled `dxvk.conf` via `DXVK_CONFIG_FILE`.
3. Restore `*.win_dxvk_disabled` on process exit (never break dual-boot/portable Windows usage of the same folder).

---

## 3. Zero-Compromise Dual-Target C/C++ Guards (`IsRunningUnderWine()`)

### Symptom
- Windows-specific DWM/driver workarounds work cleanly on Windows 10/11, yet deadlock or blank the screen under Wine + Gamescope (e.g., `golem_br-far_cry-crash-42646` hung right after `LoadConfiguration` inside a mid-init `pRenderer->ChangeResolution(1920, 1200, 32, 60, true)` before the message pump existed).

### Root Cause & Standard Rule
- **Never delete Windows features or maintain a separate Linux fork.**
- Gate **strictly** the Windows-DWM/kernel-driver workarounds using a cached `ntdll!wine_get_version` probe:

```cpp
static bool IsRunningUnderWine() {
    static int s_cached = -1;
    if (s_cached < 0) {
        HMODULE ntdll = GetModuleHandleA("ntdll.dll");
        s_cached = (ntdll && GetProcAddress(ntdll, "wine_get_version") != nullptr) ? 1 : 0;
    }
    return s_cached == 1;
}
```

### What Belongs Behind `!IsRunningUnderWine()` (and What Stays Shared)
- **Windows-only (skip under Wine/Gamescope):**
  - `DllMain`-time COM/vtable `D3D9Ex` upgrade hooks (`InstallD3D9ExUpgradeHook()`).
  - Polling Win32 `SetWindowLong(WS_POPUP)` / `SetWindowPos(..., SWP_FRAMECHANGED)` style rewrites after `CreateDevice()` (breaks Gamescope surfaces).
  - Calling renderer `ChangeResolution()` / `Reset()` mid-init before `WinMain`'s message loop starts.
  - Binary hot-swapping audio backends on live device-arrival callbacks (`IMMNotificationClient`).
- **Keep 100% shared across Windows & Proton:**
  - Gameplay fixes, controller/XInput/SDL input mapping, HUD/UI scaling, FOV/aim/vehicle mechanics, save/portability `User Data/` isolation, and `ClipCursor`-based cursor confinement when captured.

---

## 4. Reading `port.log` on SteamOS: Normal Noise vs. Real Hangs

Do **not** mistake standard SteamOS/Gamescope/Proton stderr messages for bugs:
- **Harmless normal SteamOS stderr chatter (expected on healthy launches too):**
  - `ATTENTION: default value of option vk_xwayland_wait_ready overridden by environment.`
  - `ATTENTION: default value of option vk_wsi_force_swapchain_to_current_extent overridden by environment.`
  - `[Gamescope WSI] Atom of T was wrong type. Expected XCB_ATOM_CARDINAL.`
  - `016c:err:openxr:get_vulkan_extensions Error getting openxr_vulkan_instance_extensions, status 0x2.`
  - `info: <<<<<<< UNLOADING D7VK <<<<<<<` (DXVK probing D3D7 vs D3D9)
- **How to diagnose an actual hang:**
  - Check **where the game's own log stops** (`crash_logs/log.txt` or `userdata/port.log`):
    - Stops at `Creating D3D device` **before** mod DLL load → display mode / `systemcfgoverride.cfg` / DXVK wrapper conflict *before* mod code ran.
    - Stops **after** `LoadConfiguration` / mod init log lines → mod init hook called `ChangeResolution()`, `Reset()`, or Win32 `SetWindowPos` before the message loop started.

---

## 5. Pre-Release Checklist for Windows PC Ports Heading to Proton
1. Verify `Golem` >= `0.1.54` (`DisableBundledWindowsDxvkForProton` + `PrepareProtonCryEngineDisplayConfigs` w/ `systemcfgoverride.cfg` + landscape DRM normalization + `IsMutableConfigPath`).
2. Verify all desktop-only DWM/driver hacks inside mod DLLs check `!IsRunningUnderWine()`.
3. Confirm `userdata/active_session.json` -> `[AUTO HANG / FORCE-QUIT REPORT]` auto-packs `log.txt` + `port.log` if force-quit (`ExitCode=-9`), so remote debugging works in one launch without guessing.
