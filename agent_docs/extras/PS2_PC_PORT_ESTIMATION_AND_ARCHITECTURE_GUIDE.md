# PS2 PC Port Estimation, Black-Box Code Sizing & Architecture Guide

> **Scope:** Empirically calibrated estimates from completed Kiln PS2 ports (*Evergrace*, *Eternal Ring*, *Shadow Tower Abyss*, *Michigan: Report from Hell*, *Echo Night: Beyond*, and *Mercenaries (USA)* `SLUS_209.32`) plus upcoming large PS2 benchmarks (*GoldenEye: Rogue Agent*, *Darkwatch*, *Urban Chaos: Riot Response*). All numbers below are measured directly from `Kiln/semantic/` and `Kiln/pc port/`.

---

## 1. Empirical Cross-Game Size & Ratio Table

| Game | `recomp/src/` (Black-Box C++) | `decomp/src/` (Clean C99) | `game/recomp_bridge/` (Handwritten) | Built `.exe` |
| :--- | :--- | :--- | :--- | :--- |
| **Evergrace** | `2,305` files (`1,096,985` LOC) | `186` files (`84,366` LOC) | `15` files (`9,199` LOC) | *(not built)* |
| **Eternal Ring** | `3,366` files (`1,223,888` LOC) | `1,731` files (`137,792` LOC) | `15` files (`7,670` LOC) | *(not built)* |
| **Shadow Tower Abyss** | `2,457` files (`1,280,015` LOC) | `97` files (`81,153` LOC) | `16` files (`8,695` LOC) | `29.4 MiB` |
| **Michigan: Report from Hell** | `2,768` files (`2,005,229` LOC) | `121` files (`71,524` LOC) | `14` files (`7,489` LOC) | `181.4 MiB` |
| **Echo Night: Beyond** | `4,647` files (`2,753,542` LOC) | `364` files (`139,384` LOC) | `15` files (`7,820` LOC) | `58.1 MiB` |
| **Mercenaries (USA)** (`SLUS_209.32`) | `13,869` files (`6,715,342` LOC) | `811` files (`299,343` LOC `.c` + `198,972` LOC `.h`) | `17` files (`9,891` LOC) | `123.9 MiB` |
| **GoldenEye: Rogue Agent (USA)** *(upcoming)* | `24,445` files (`8,841,613` LOC) | `7` files (`417` LOC) | — | — |
| **Darkwatch (USA)** *(upcoming)* | `18,001` files (`10,154,711` LOC) | `265` files (`163,543` LOC) | — | — |
| **Urban Chaos: Riot Response (USA)** *(upcoming)* | `12,379` files (`10,809,917` LOC) | `7` files (`443` LOC) | — | — |

**Shared `ps2-port-core` Foundation (Reused ~99% Across Every PS2 Port):**
- `port/` (HAL, DMAC, VIF/VU1, `paraLLEl-GS`, `pcr` Vulkan renderer, audio, overlay, controls, saves): **`230` files, `142,803` LOC**
- `third_party/` (`ico-audio`, `libchdr`, Granite/Vulkan, Dear ImGui, etc.): **`738` files, `816,448` LOC**
- **Combined shared base:** `~959K` LOC already built and battle-tested.

---

## 2. Black-Box Code Estimate Rules

1. **PS2Recomp Black-Box Expansion (from ELF `.text`):**
   - *Mercenaries (USA)* (`SLUS_209.32`): `4.17 MB` ELF, `3,794,712` bytes `.text`, `12,535` total named functions (`9,373` game + `3,162` SDK quarantined).
   - Generated C++ rule of thumb: **`~1.77 LOC per byte of .text`** (`~536 LOC per function`).
   - Quick formula: `black_box_loc ≈ elf_text_bytes * 1.77`.

2. **Clean C99 Decomp Compression:**
   - Clean C99 source is **`~22× smaller`** than PS2Recomp output (`299,343` `.c` LOC vs `6,715,342` `recomp/src/` LOC on *Mercenaries*).

3. **The Big Insight — Handwritten Bridge Size Barely Grows:**
   - Across a **`6×` jump** in black-box size (`1.1M` → `6.7M` LOC), handwritten `game/recomp_bridge/` stayed almost flat at **`7.5K–9.9K` LOC (`14–17` files)**.
   - Roughly **`~5K` LOC** is reusable bridge scaffolding (`bridge_runtime.cpp`, `bridge_syscalls.cpp`, `bridge_stubs.cpp`, runtime headers/macros).
   - Only **`~2.5K–4.5K` LOC (`< 0.15%` of black-box LOC)** is genuinely game-specific glue. *Mercenaries (USA)* breakdown:
     - `bridge_multistream.cpp`: `1,384` lines (Sony MultiStream `0x12345` SPU2 audio backend + disc streaming)
     - `bridge_vu0.cpp`: `884` lines (VU0 macro/micro-mode interpreter + COP2 flags)
     - `merc_port_hooks.cpp`: `354` lines (`WaitNextTick`, `libpad2`/`libdbc`/`libvib`, gameplay/cutscene flags)
     - `extra_jtbl_addrs.txt`: `329` lines (`327` missing PS2Recomp jump-table dispatch entries)
     - `merc_recomp_main.cpp`: `264` lines (ELF boot, stack/heap setup, launch config)
     - `merc_menu_mouse.cpp`: `117` lines (point-and-click menus + mouse wheel pulse)
     - `merc_ps2_layouts.h`: `95` lines (32-bit guest RDRAM `_Static_assert` layouts)

4. **Why Black-Box Size *Still* Matters:**
   - **Compile/link wall time:** Unity batching + compiling `register_functions.cpp` at **`-O0`** is mandatory at `6M–11M` LOC to keep incremental rebuilds fast (`~4–13s` on *Mercenaries*).
   - **Linear scaling of recompiler edge cases:** Bigger `.text` linearly produces more missing jump-table targets, split delay slots, COP2/VU0 macro-flag sites, and unstubbed SDK routines.
   - **Output binary size:** Expect **`30–180 MiB`** `.exe` depending on static tables, code density, and optimization level.

---

## 3. Time Approximation Model

Calibrated directly from *Mercenaries (USA)* (`~3 hrs` wall time for the native PC port after Stages 0–5 clean C99 decomp finished; `recomp_bridge/` edits spanned `21:08` → `23:59` on 2026-12-23):

### Phase Breakdown

| Phase | With Clean C99 Decomp | Blind (Recomp-Only) | Primary Scaling Driver |
| :--- | :--- | :--- | :--- |
| **1. Scaffold & First Link** | `20–45 min` | `20–45 min` | `+15–30 min` for `8M–11M` LOC unity/link setup |
| **2. Cold-Boot Convergence** | `30–90 min` | `1–3 hrs` | `.text` size, custom SDKs, VU0/DMAC/VIF1 edge cases, `jtbl` gaps |
| **3. Renderer Bring-Up** | `30–120 min` | `1.5–4 hrs` | GS engine era & tricks (`paraLLEl-GS` oracle first, then `pcr` fixes) |
| **4. Audio & IOP RPC** | `15–60 min` | `2–4 hrs` | Standard `LIBSD`/`FSIOPSND` vs custom MultiStream / CRI / studio `.IRX` |
| **5. Blueprints, FF, Controls & 30s Live Smoke/Verify** | `30–45 min` | `30–45 min` | Nearly fixed overhead (`13/13` Kiln capabilities, `16:9` & `16:10` UI, `ctest`) |

### Tiered Total PC Port Estimates (Post-Intake)

| Game Tier (`recomp/src/` Black-Box LOC) | Examples | With Clean C99 Decomp | Blind (Recomp-Only) |
| :--- | :--- | :--- | :--- |
| **Small (`1M–2M` LOC)** | *Evergrace*, *Eternal Ring*, *Shadow Tower Abyss*, *Michigan* | **`~2–3 hrs`** | **`~4–7 hrs`** |
| **Mid / Late (`3M–7M` LOC)** | *Echo Night: Beyond*, *Mercenaries (USA)* | **`~3–4.5 hrs`** | **`~7–12 hrs`** |
| **Giant (`8M–11M` LOC)** | *GoldenEye: Rogue Agent*, *Darkwatch*, *Urban Chaos* | **`~4.5–6.5 hrs`** | **`~10–16+ hrs`** |

> **Why Clean Decomp Gives a `~2×–3×` Speedup on Porting:** Reading clean C99 headers/code turns blind reverse-engineering into minutes. On *Mercenaries*, reading `mission_script_mgr_*.c`, `red_sound_manager_core.c`, and `red_pcm_source.c` decoded the entire Sony MultiStream `0x12345` protocol in `< 15 min` and produced working `48 kHz` stereo audio (`peak=8729`, `rms=443.64`) on the **very first build**.

---

## 4. What It All Takes to Make a Functional Native PS2 PC Port (8 Core Pillars)

1. **Static Recompiled CPU Core & Dispatch Integrity**
   - Full `recomp/src/` compilation with unity batching and `-O0` on `register_functions.cpp`.
   - Recover missing indirect jump-table targets (`extra_jtbl_addrs.txt`) and patch split delay slots without mutating read-only `recomp/`.
   - **64-bit host / 32-bit guest safety:** Never cast `rdram + guest_addr` to decomp C structs with native `T *` pointers. Use explicit 32-bit byte offsets / `uint32_t` guest pointers / `_Static_assert`-checked `*_ps2_layouts.h` headers verified under both C99 and C++20.

2. **EE Kernel, Cooperative Threading, Syscalls & Memory Map Hygiene**
   - Accurate `SetupThread`/`InitThread`/`ReferThreadStatus` priorities (avoid starving priority-`1` helper threads), semaphores (`PollSema`/`SignalSema`), syscall table entries, and heap/callback stack bounds well below `crt0`'s main stack (`0x01F00000..0x02000000`).

3. **Coprocessors & DMA Pipelines**
   - VU0 macro/micro-mode + COP2 flag accuracy (e.g., `vsub $vf0` → `vu0_mac_flags`).
   - VU1 execution + VIF0/VIF1 unpacking + synchronous DMAC snapshots (`DmaSnapshot` before `STR` returns so game-thread buffer reuse never drops draws).
   - `D_SADR` scratchpad DMA (channels 8/9), `D_STAT` `CIS[ch]` latching, and `port_dmac_wait(1); port_dmac_wait(2);` before `port_vsync()` to prevent fast-mode `paraLLEl-GS` chain races.

4. **Disc / Archive Streaming & IOP RPC Emulation**
   - Read-only `.chd`/`.iso` streaming (`libchdr`), flexible `cdrom0:`/`\`/`;1` path lookup, and zero retail media inside `out/` or `releases/`.
   - Keep static IOP module buffers strictly disjoint from `sceSifAllocIopHeap` (`IOP_HEAP_START = 0x00040000`) and staging scratch buffers below `IOP_RAM_SIZE = 0x00200000`.
   - Implement compatibility RPC servers for custom middleware (e.g., `0x12345` MultiStream, `0x101A` FromSoftware, `SDRDRV`).

5. **Dual Graphics Backends (`paraLLEl-GS` Oracle + `pcr` Native Vulkan)**
   - Keep **`paraLLEl-GS`** (`--renderer gs`) as the pixel-truth visual oracle for debugging sky/blend/font/post-process anomalies.
   - Use **`pcr`** (`--renderer pc`) for high-speed native Vulkan rendering: skip unresolved textured draws *before* `colour_surface()`/`drawn_over()` (prevents TextureStore poisoning), handle `PSMT8` Z-buffer fog/sky clears (`Z == 0` quad) and double-speed upper-page Z-clear aliases, strip CRT interlace `+8` subpixel offsets, coalesce surface uploads, clamp edge wrap-bleed, and apply Hor+ widescreen without double-squeezing `PATH 3` 3D geometry.

6. **48 kHz Software SPU2 Audio (`ico-audio`)**
   - Always guard SPU2 writes with `port_audio_sync(now); port_audio_lock(); sd_set_time(now); ... port_audio_unlock();` strictly outside custom RPC mutexes.
   - Verify `SPU2_SD_CORE_MUTE_ENABLE` polarity (`ATTR` bit 14: `1` = unmuted).
   - Support sound-bank uploads (`sd_voice_trans`), one-shot SFX, double-buffered interleaved stereo MIB ADPCM streams (with ADPCM loop-flag patching and active-voice status reporting in RPC replies), and AutoDMA FMV PCM (`sd_block_trans`).

7. **Input, Saves & Universal Kiln Blueprints (`13/13` Capabilities)**
   - Default Borderless Windowed at Desktop Native resolution (`16:9`, `16:10`, `4:3`, ultrawide) with VRR-safe swapchains and gameplay-only horizontal FOV slider (`70–120°`, default `80°`).
   - Dear ImGui `F1` overlay (9 visible sidebar tabs, no scrollbar, zero whole-pane highlight), universal gamepad chords (`Select + Start/R3/R1/L1`), `Modern | Classic | Custom` rebinding, Menu Mouse UX (hover/LMB/RMB/wheel + 1s idle auto-hiding retro pixel cursor + intro skips).
   - True `8 MB` folder memory card (`userdata/memcard/`), `F5`/`F9` save states, HAL-level `F8` Fast-Forward (`3.0x` default with audio), developer-only `F12` bug report zip packager, and A→Z siloed `mods/`.

8. **Zero-Tolerance Live Verification & Knowledge Harvest**
   - Run a **>= 30-second live smoke test** (`2,800` frames on *Mercenaries*) dumping timestamped PNGs across boot → menus → cutscene/gameplay + `audio.wav`, visually inspect **every** PNG, and verify non-zero PCM (`peak > 500`, `rms > 20`).
   - Verify real-time vs Fast-Forward pacing (`5.07s` vs `0.68s` for 300 frames = **`7.46×`** on *Mercenaries*), `file` PE32+ x86-64 check, zero retail media check, standalone C99 + C++20 `*_ps2_layouts.h` syntax check, and `ctest --output-on-failure`.
   - Clean all temporary `_smoke_*` dirs, backport confirmed symbols to `decomp/config/symbol_addrs.txt`, harvest new root causes into GDDS (`PS2_DECOMP_AND_RENDERING_PLAYBOOK.md` + `GDDS.md`), and run `Kiln --status-json`.
