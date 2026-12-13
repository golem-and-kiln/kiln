---
id: pc-full-portability
title: 100% Portable PC Game
category: PC Standard
platforms: pc
genre: Prerequisite
donor_game: Far Cry / Kabus 22 / Chernobyl Trilogy
summary: Keep 100% of saves, configs, logs, caches, screenshots, codecs, and Registry settings strictly inside the game's root folder (User Data/) so zero files or Registry keys ever escape to AppData, Documents, ProgramData, or HKCU/HKLM.
tags: pc, portable, user-data, appdata, documents, registry, zero-pollution, isolation, saves, configs
---

# 100% Portable PC Game

Zero-host-pollution standard for every Golem PC game mod, patcher, and semantic decompilation project. Moving, copying, zipping, or launching the game folder from any drive letter on Windows — or inside Wine/Proton on Linux/SteamOS — leaves **nothing** behind in `%APPDATA%`, `%LOCALAPPDATA%`, `%USERPROFILE%\Documents`, `Saved Games`, `%PROGRAMDATA%`, `System32`/`SysWOW64`, or the Windows Registry (`HKCU`/`HKLM`).

> **Reference Implementations in Workspace:**
> - **Far Cry (CryEngine 1):** `R:\PC Games\Far Cry\utilities\docs\portability_guide.md`, `utilities/run-modded.cmd`, `utilities/src/CryGame/` (`GameLoading.cpp` / `ScriptObjectGame.cpp`)
> - **Kabus 22 (Acknex A6.31):** `R:\PC Games\Kabus-22\utilities\docs\portability_guide.md`, `utilities/run-modded.cmd`, `utilities/apply_patches.ps1`
> - **Chernobyl Trilogy (Argon 4/5):** `R:\PC Games\Chernobyl Trilogy\Chernobyl Commando\utilities\docs\portability_guide.md` (`CTA` & `ChUnder` parity docs)

---

## Blueprint Checklist

- **Self-Contained `User Data\` Folder:** Store all saves, configs, logs, shader caches, and screenshots strictly inside `<GameRoot>\User Data\` with zero files touching `%APPDATA%`, `%LOCALAPPDATA%`, or `Documents`.
- **Zero Windows Registry Writes:** Redirect or neutralize all `HKCU`/`HKLM` game and SDK writes (graphics options, profiles, CD-keys, Discord RPC, compat shims) into local files inside `User Data\Configs\`.
- **Clean Known-Folder Redirection:** Intercept `SHGetFolderPath*`, `SHGetSpecialFolderPath*`, `SHGetKnownFolderPath`, and profile/INI APIs so legacy Windows path lookups resolve inside the game folder.
- **No System-Wide Runtime or Codec Installs:** Bundle local DirectX wrappers (`dgVoodoo2`, `DXVK`, `D3DRM.DLL`, `d3dx9_43.dll`) and modernize legacy codecs or CD-audio paths so no optical drive or `System32` registration is needed.
- **Proton & Drive-Move Safe:** Avoid absolute paths in configs, keep DPI/DXVK environment variables scoped to launch scripts, and bridge legacy engine folders safely without breaking when moved to a new drive or SteamOS handheld.

---

## 1. Static & Runtime Escape Audit

Before implementing isolation on any PC title, locate every external filesystem and Registry touchpoint:

1. **PE Import Address Table (IAT) Audit (`iat_callers.md` / `dumpbin /imports`):**
   - **Folder / Environment Lookups:** `SHGetFolderPathA/W`, `SHGetSpecialFolderPathA/W`, `SHGetKnownFolderPath`, `GetEnvironmentVariableA/W`, `ExpandEnvironmentStringsA/W`, `GetWindowsDirectoryA/W`, `GetTempPathA/W`, `GetCurrentDirectoryA/W`.
   - **Registry Calls (`ADVAPI32.dll`):** `RegOpenKeyExA/W`, `RegCreateKeyExA/W`, `RegQueryValueExA/W`, `RegSetValueExA/W`, `RegDeleteValueA/W`.
   - **Legacy Profile INI Calls (`KERNEL32.dll`):** `GetPrivateProfileStringA/W`, `WritePrivateProfileStringA/W`, `GetPrivateProfileIntA/W` (unqualified filenames default to `C:\Windows\`, never CWD).
2. **String Xref Audit (`strings_xrefs.md`):**
   - Search for `Software\`, `HKEY_`, `AppData`, `My Games`, `Saved Games`, `Documents`, `.ini`, `.cfg`, `.sav`, `.dat`, `CDROM`, and optical audio paths (`%c:\music\bgm??.wav`).
3. **Runtime Diff Check:**
   - Snapshot `%APPDATA%`, `%LOCALAPPDATA%`, `%USERPROFILE%\Documents`, `%PROGRAMDATA%`, and `HKCU\Software\<Publisher/Title>` before first launch, play and change every graphics/audio/control setting, create a save, take a screenshot, quit, and diff again.

---

## 2. Canonical `<GameRoot>\User Data\` Directory Layout

Keep all user-mutable state inside a single clean tree next to the modded executable (matching Far Cry and Kabus 22):

```text
<GameRoot>/
├── User Data/
│   ├── Configs/          # Engine INIs, display/audio settings, keybinds, profiles
│   │   └── registry.ini  # Local backing store if Reg* APIs are redirected
│   ├── Save/             # Savegames, quicksaves, playtime/state files
│   ├── Logs/             # Engine logs, crash dumps, DXVK logs & state cache
│   ├── Screenshots/      # In-game captures
│   ├── AppData/          # (Only if OS/third-party DLLs write via %APPDATA%/%LOCALAPPDATA%)
│   │   ├── Roaming/
│   │   └── Local/
│   └── Documents/        # (Only if engine uses My Documents via KnownFolder hook)
└── ...                   # Read-only game binaries, DLL wrappers, & archives
```

> **Packaging Rule:** Installers and release ZIPs (`build_installer.py` / `mods/` deltas) include default `Configs\` templates where needed, while **excluding** runtime `Save\`, `Logs\`, `Screenshots\`, and `registry.ini` so updates never clobber a player's saves or personal settings.

---

## 3. Three Containment Layers (In Priority Order)

Apply the cleanest layer available for the project's codebase:

### Layer A — Direct Source / Semantic Decomp Redirection *(Preferred)*
When you have the SDK source (e.g., Far Cry `CryGame.dll` redirecting `"game.cfg"` -> `"User Data/Configs/game.cfg"`) or lifted decomp C99 source:
- Rewrite file path builders directly to resolve relative to `User Data\` using executable-relative paths (`GetModuleFileNameA`), **not** arbitrary CWD assumptions.
- Replace Registry config helpers (`Config_ReadRegistryValue` / `Config_WriteRegistryValue` -> e.g. `HKCU\Software\...`) with plain-text `.ini` helpers (`GetPrivateProfile*` / `WritePrivateProfile*` using an explicit `.\User Data\Configs\settings.ini` path so Windows never falls back to `C:\Windows\`).

### Layer B — Proxy DLL + MinHook Win32 API Redirection *(For Closed-Source / Mixed Binaries)*
When patching closed binaries (`EXE`, third-party plugins, audio/video DLLs) or before full recompilation:
- Ship a minimal proxy DLL (`dinput8.dll`, `ddraw.dll`, `d3d9.dll`, or `version.dll`) with MinHook (`toolchain/pc/minhook`) loaded in process before `WinMain`:
  1. **Known Folders Hook:** Redirect `SHGetFolderPathA/W`, `SHGetSpecialFolderPathA/W`, and `SHGetKnownFolderPath` (`FOLDERID_Documents`, `FOLDERID_SavedGames`, `FOLDERID_RoamingAppData`, `FOLDERID_LocalAppData`) to `<ExeDir>\User Data\Documents` or `User Data\AppData\*`.
  2. **Virtual Registry Hook:** Hook `RegOpenKeyEx*`, `RegCreateKeyEx*`, `RegQueryValueEx*`, `RegSetValueEx*`, and `RegCloseKey`. When `subkey` matches the game's `Software\<Vendor>\<Game>` key, return a synthetic `HKEY` handle backed by `<ExeDir>\User Data\Configs\registry.ini` (pass unrelated OS keys such as `HKLM\Software\Microsoft\Direct3D` through read-only).
  3. **Absolute INI Path Fix:** Intercept `GetPrivateProfile*` / `WritePrivateProfile*` when `lpFileName` lacks a `\` or `/` and rewrite it to `<ExeDir>\User Data\Configs\<lpFileName>`.
- **Binary Third-Party SDK Neutralization:** Audit bundled SDK DLLs too — e.g., Kabus 22's `kabus_rpc.dll` binary-patches `Discord_Register` / `Discord_RegisterSteamGame` so Rich Presence keeps working without ever writing `HKCU\Software\Classes\discord-*` keys.

### Layer C — Launcher Environment Isolation & Runtime Bridging
Use launch scripts (`utilities/run-modded.cmd`) and environment scoping as a clean belt-and-suspenders wrapper:
- **Scoped Env Vars:**
  - `DXVK_LOG_PATH="%USER_DATA%\Logs"` and `DXVK_STATE_CACHE_PATH="%USER_DATA%\Logs"`
  - `set "__COMPAT_LAYER=HighDPIAware"` (process-local DPI scaling without writing `HKCU\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers`)
  - Optionally scope `APPDATA` / `LOCALAPPDATA` / `TMP` for third-party middleware when running standalone Windows launches (verify Wine/Proton compatibility first; never break Steam/Wine prefix tools that rely on host env).
- **NTFS Junctions / Hardlinks + Post-Exit Sweep (Windows legacy engines):**
  - When a legacy engine hardcodes CWD paths (`Screenshots\`, `Profiles\`, `_data\saves\`, `log.txt`, `options.k22`, `acklog.txt`), bridge them into `User Data\` via `mklink /J` / `mklink /H` and sync stray root files (`shot_*`, playtime files) on exit.
  - **Portability Caveat:** Hardlinks stay valid only on the same NTFS volume, and junctions/Wine symlinks require attention if copied across machines. Whenever launching directly from **Golem** (or Proton on SteamOS), prefer **Layer A** or **Layer B** (`GetModuleFileName`-relative hooks) or let the launcher recreate links automatically on startup.

---

## 4. Zero-Install Local Runtimes, Wrappers & Codecs

A folder isn't truly portable if launching on a fresh PC demands host installers, optical drives, or admin rights:
- **Local Graphics & Legacy DirectX DLLs:** Place `DDraw.dll` + `D3DImm.dll` + `dgVoodoo.conf` (`dgVoodoo2`), `d3d9.dll` (`DXVK`), `D3DRM.DLL`, or 32-bit `d3dx9_43.dll` directly alongside the executable instead of requiring system-wide DirectX June 2010 / codec setups.
- **Replace Legacy OS Codec Registrations:** Transcode Indeo 4/5 (`IV41` / `ir50_32.dll`) or OggDS (`OggDS0995.exe`) cutscenes to native Windows streams (`WMV9` / `ASF`, as done in Kabus 22) or in-engine playback so nothing ever needs registering in `System32`.
- **Bypass Optical Drive / CD Checks:** Redirect `%c:\music\bgm??.wav` or CD-ROM asset probes to local paths inside `<GameRoot>\music\` (as done in Midgard's 30-byte `0x4574A` fix).

### Proton / SteamOS Handheld Launch & First-Launch Display Portability
Keep one unified Windows build (zero Linux forks, zero lost Windows features) while avoiding classic handheld Proton traps:
- **Auto-Adapt Display Configs Pre-Launch in `Golem`:** Both legacy `640x480`/`800x600` first-launch defaults and oversized desktop `2560x1440` borderless configs can break or hang DX9 `CreateDevice()` on `1920x1200`/`1280x800` Gamescope screens before mod code even runs. `Golem` adapts engine configs (`system.cfg` **and** `systemcfgoverride.cfg`, etc.) to fullscreen + landscape handheld resolution pre-launch, and `HandheldStorageManager` marks `< 64 KB` `.cfg`/`.ini`/`.conf` files mutable for delta updates.
- **Isolate Bundled Windows DXVK Under Proton:** Temporarily move bundled Windows DXVK DLLs (`d3d9.dll`, `dxgi.dll`, etc.) aside (`*.win_dxvk_disabled`) so Proton uses its own Gamescope-tuned DXVK while still forwarding `DXVK_CONFIG_FILE`.
- **Gate Windows-Only DWM/Driver Hacks Behind `!IsRunningUnderWine()`:** Check `GetProcAddress(GetModuleHandleA("ntdll.dll"), "wine_get_version") != nullptr` before running `DllMain` D3D9Ex hooks, Win32 borderless `SetWindowLong`/`SWP_FRAMECHANGED` polling, or pre-message-loop `ChangeResolution()` calls. See [`agent_docs/extras/codex/pc/100_era_foundations/140_windows_pc_ports_on_proton_and_gamescope.md`](../agent_docs/extras/codex/pc/100_era_foundations/140_windows_pc_ports_on_proton_and_gamescope.md) for full details and log triage.

---

## 5. Workspace Reference Matrix

| Game | Current Status | Isolation Mechanism |
| :--- | :--- | :--- |
| **Far Cry** | **100% Portable** | `CryGame.dll` C++ redirects + `User Data/` junctions & hardlinks (`Profiles/`, `Save/`, `Screenshots/`, `Shaders/Cache/`, `Logs/`) + `DXVK_*` env vars. |
| **Chernobyl Trilogy** (`CC`, `CTA`, `ChUnder`) | **100% Portable** | Argon 4/5 natively avoids `SHGetFolderPath*`; `CTA` & `ChUnder` omit `ADVAPI32.dll` entirely; all `save/`, `ar.cfg`, and `!console.txt` stay in root; `HighDPIAware` avoids `AppCompatFlags`. |
| **Kabus 22** | **100% Portable** | `User Data/` junctions/hardlinks (`_data/saves/`, `K22.ini`, `options.k22`, `acklog.txt`) + post-exit sweep + binary-patched `kabus_rpc.dll` (zero `HKCU\...\discord-*`) + WMV9 cutscenes (no Indeo/OggDS). |
| **Midgard (1998)** | **Partial — Registry Escape** | Saves (`player.dat`, `game00.dat`), `music\BGM*.wav` (`0x4574A`), `D3DRM.DLL`, and `dgVoodoo2` are all local (no `AppData`/`Documents`), **but** `Midgard-en.exe` still reads/writes `HKCU\Software\BAROQUE\Midgard\Main` via `Config_ReadRegistryValue`/`Config_WriteRegistryValue` (`NoDither`, `NoFilter`, `NoAlpha`, `NoFog`, `DirectSound`, `MusicDevice`). |

---

## 6. Verification Checklist

1. **Zero Escape File Audit:** Launch, configure graphics/controls, play, save, take a screenshot, and quit — verify zero new files or folders in `%APPDATA%`, `%LOCALAPPDATA%`, `%USERPROFILE%\Documents`, `Saved Games`, `%PROGRAMDATA%`, or `C:\Windows\`.
2. **Zero Registry Footprint:** Verify `HKCU\Software\<Vendor/Title>` and `HKCU\Software\Classes\discord-*` remain untouched after a full play session, and compat/DPI settings do not persist to `HKCU\...\AppCompatFlags\Layers`.
3. **Relocation Test:** Move or rename `<GameRoot>` (e.g., to a different folder or drive letter), launch immediately, and confirm saves and custom settings reload cleanly with no recreated host folders or broken paths.
4. **Fresh Environment / Proton Test:** Confirm the game boots cleanly without pre-installed legacy codecs, DirectX redistributables, or optical drives, and handles NTFS vs. Linux/Proton paths gracefully.
