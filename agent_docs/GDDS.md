# Golem Reference Library — GDDS (Gaming Dewey Decimal System)

> **Purpose:** Permanent, integer-indexed engineering knowledge base (`000`–`600`) shared across all Kiln decompilation and native PC port projects, so solved hardware quirks, recompiler traps, and microcode/renderer bugs are never rediscovered twice.
>
> **Important Boundary:** Do **not** write into [`reference_library/`](../reference_library) — that directory (and `reference_library[]` in `golem_context.json`) holds strictly read-only upstream vanilla decomps and PC ports. All project-learned specifications, postmortems, and port patterns belong here under [`agent_docs/`](./).

---

## 1. Dewey Decimal Shelf Classification (`000`–`600`)

| Call Number | Scope of Reuse | Where It Lives |
| :--- | :--- | :--- |
| **`000`** | **Catalog & Symptom Triage** | Shelf `000_catalog/` per platform + [`agent_docs/extras/codex/`](extras/codex) |
| **`100`** | **Hardware, ABI, Audio & Watchdog Realities** | Console/OS timing, FPU register modes, DMA/SPU/AI audio pacing, hardware timers |
| **`200`** | **SDKs, Scripting VMs & Compiler Quirks** | `libultra`, Psy-Q, EE/VU toolchains, Lua 4.0/5.x, GCC/MIPS calling conventions |
| **`300`** | **Engines, Microcodes, Formats & Rendering** | Custom RSP microcodes (`F3DJFG`/`F3DDKR`), `RT64`, GS/GPU pipelines, `N64Recomp` fallthroughs/overlays, archive & save specs |
| **`400`** | **Game Indexes & Atlases** | Per-game ground truth, symbol/struct maps, and `semantic/<Game>/decomp/docs/` |
| **`500`** | **Active Game Port & Mod Ledgers** | Per-game port/mod notes inside `pc port/<Game>/` or active workspaces |
| **`600`** | **Reusable Tooling & Scripts** | [`toolchain/`](../toolchain) + automated verification/generation scripts |

---

## 2. Shelf Directory Index

### Nintendo 64 (`N64Recomp` + `N64ModernRuntime` + `RT64`)
- [`000_N64_GDDS_INDEX.md`](extras/codex/n64/000_catalog/000_N64_GDDS_INDEX.md) — N64 GDDS catalog & symptom-to-call-number lookup table
- [`101_N64_MIPS3_FR1_AUDIO_AND_WATCHDOGS.md`](extras/codex/n64/100_hardware/101_N64_MIPS3_FR1_AUDIO_AND_WATCHDOGS.md) — MIPS3 `SR_FR = 1` FPU mode, `audio_sdl.cpp` pacing (`22020 Hz` / `osAiGetLength`), 11-VI SP/DP watchdogs & `RT64` config invariants
- [`301_RAREWARE_F3DJFG_F3DDKR_RT64_SPEC.md`](extras/codex/n64/300_microcodes_and_porting/301_RAREWARE_F3DJFG_F3DDKR_RT64_SPEC.md) — Rareware `F3DJFG`/`F3DDKR` opcodes, `RSP::modifyGeometryMode` keep-mask gotcha, billboard slot-2 MVP clobber, and widescreen ortho vignette (`1px` scissor gap + `G_EX_ASPECT_STRETCH`)
- [`302_N64RECOMP_FALLTHROUGHS_AND_MULTI_ENTRY.md`](extras/codex/n64/300_microcodes_and_porting/302_N64RECOMP_FALLTHROUGHS_AND_MULTI_ENTRY.md) — Auditing & patching MIPS fallthrough functions (`Cosf` -> `Sinf`, `gen_anim_data_single`), multi-entry ASM splits, and 1-entry jump tables
- [`303_GOLEM_MENU_MOUSE_UX_STANDARD.md`](extras/codex/n64/300_microcodes_and_porting/303_GOLEM_MENU_MOUSE_UX_STANDARD.md) — Golem Universal Menu Mouse UX Boilerplate (`Point-to-Select`, `LMB = A`, `RMB = B`, scroll/sliders, non-fighting hybrid input, 4:3 projection, cursor handoff)
- [`304_N64_RECOMP_RT64_MUSYX_SAFEGUARDS.md`](extras/codex/n64/300_microcodes_and_porting/304_N64_RECOMP_RT64_MUSYX_SAFEGUARDS.md) — `N64ModernRuntime` + `RT64` rendering (`sp_complete()` after `send_dl()`, `Presentation::Console`, SI starvation, `L3DEX` `0xAF`, audio `s16` underflow, Combo Pak, RDRAM F5/F9 & F8)
- [`305_ACCLAIM_IGUANA_N64_ENGINE_SPEC.md`](extras/codex/n64/300_microcodes_and_porting/305_ACCLAIM_IGUANA_N64_ENGINE_SPEC.md) — Acclaim / Iguana (*Armorines* / *Turok 2/3* lineage): `.ext1` TLB overlays, `F3DEX2.NoN fifo` triple-FB/double-pool `OS_EVENT_SP` race, RNC1/RNC2 ASM, `osAiGetStatus` FIFO pump, SI-sync & pak probe, `SwarmMenu` 3D preview & Look Spring
- [`401_CASTLEVANIA_LOD_RECOMP_ATLAS.md`](extras/codex/n64/400_game_indexes/401_CASTLEVANIA_LOD_RECOMP_ATLAS.md) — *Castlevania: Legacy of Darkness* (`ND4E`) recomp globals, unlock bitmasks, damage/knockback/hitstun pipeline, NI Zlib archive format & 4-character skeletons

### PlayStation 2 & FromSoftware (`ps2`)
- [`PS2_DECOMP_AND_RENDERING_PLAYBOOK.md`](extras/PS2_DECOMP_AND_RENDERING_PLAYBOOK.md) — PS2 matching decomp, VU1/GS Vulkan renderer, Windows PC porting playbook, *Echo Night: Beyond* (`SLUS_209.28`) Stage 0–5 clean C99 semantic decomp & native PC port bring-up findings, *Shadow Tower Abyss* (`SLPS_252.17`) Stage 0–5 semantic decomp, differential shadow harness lessons (`ORA_NOINLINE` `sceVu0*`, `break 7` zero-div fuzz guard, `_mktime64`/`0x80*` RGBA lint avoidance), and native PC port runtime/IOP/SPU2 fixes (`D_SADR` channels 8–9, callback stack isolation, `0x101A` Channel 3/4/5 + `SShd` ADS + CSL `Setb`/`Sesq`/`Vagi` routing via Core 1 `AVOL`/`MMIX`), and *Mercenaries: Playground of Destruction* (`SLUS_209.32`) Stage 0–5 full-coverage (`9,373/9,373` game fns, `808/808` Clang, `5/5` polish), PS2Recomp `jal func_XXXXXX` format, bridge header isolation, Havok/FrontendCanvas overlap, Linux dual-boot hygiene, plus native PC port fixes (`pcr` untextured early-return, `Z == 0` sky-clear quad + double-speed Z-alias mirror, `paraLLEl-GS` fast-mode `port_dmac_wait(1/2)`, and Sony MultiStream `0x12345` 48 kHz SPU2 audio backend)
- [`PS2_PC_PORT_ESTIMATION_AND_ARCHITECTURE_GUIDE.md`](extras/PS2_PC_PORT_ESTIMATION_AND_ARCHITECTURE_GUIDE.md) — Cross-game PS2 sizing & ratio table (`Evergrace` → `Mercenaries` + upcoming `8–11M` LOC titles), black-box code estimates (`~1.77 LOC/byte .text`, `~22×` C99 compression, flat `7.5K–9.9K` LOC `recomp_bridge`), calibrated time-approximation model (`2–6.5 hrs` w/ decomp vs `4–16+ hrs` blind), and the 8 core pillars required for a functional native PS2 PC port
- [`FROMSOFT_PS2_ENGINE_MATRIX.md`](extras/FROMSOFT_PS2_ENGINE_MATRIX.md) — Shared FromSoftware PS2 engine/archive/rendering patterns across titles

### PlayStation 1 (`ps1`)
- [`010_PS1_DEWEY_TAXONOMY_AND_BLUEPRINT.md`](extras/codex/ps1/000_catalog/010_PS1_DEWEY_TAXONOMY_AND_BLUEPRINT.md) — PS1 hardware (`101`–`105`), SDK/decomp (`201`–`204`), and formats/PsyCross/PGXP porting (`301`–`307`)

### PC Engines & Scripting VMs (`pc`)
- [`000_DEWEY_TAXONOMY_AND_BLUEPRINT.md`](extras/codex/pc/000_catalog/000_DEWEY_TAXONOMY_AND_BLUEPRINT.md) — PC codex catalog (`110`–`130` era foundations, `210` Lua 4.0, `310` CryEngine 1, `320` Argon, `340` KF4)
- [`140_WINDOWS_PC_PORTS_ON_PROTON_AND_GAMESCOPE.md`](extras/codex/pc/100_era_foundations/140_windows_pc_ports_on_proton_and_gamescope.md) — **Zero-Windows-Compromise Proton/Gamescope Standard:** pre-launch display adaptation (fixing both `480p` first-launch defaults & oversized desktop configs, incl. `systemcfgoverride.cfg` + handheld landscape normalization), bundled Windows DXVK isolation, `!IsRunningUnderWine()` guards, and SteamOS `port.log` triage

---

## 3. Maintenance Workflow (Micro-Checkpointing)

1. **Search GDDS First:** Before scanning thousands of lines of `recomp/generated/` or renderer code for a weird visual/audio/runtime symptom, check the matching `000`–`300` shelf (or browse it inside Golem's **GDDS** tab).
2. **Post-Decompilation Harvest Checkpoint:** After finishing semantic decompilation / passing Stage 05 (`--strict --require-polish`), log any newly proven reusable compiler/ABI quirks, SDK/overlay traps, recompiler fallthrough/multi-entry fixes, or studio engine specifications into the matching shelf and its `000` index.
3. **Post-PC-Port Harvest Checkpoint:** After finishing a PC port and passing the 30-second live smoke test, log every newly solved cross-game hardware, microcode, renderer, audio, input, or crash root cause (`symptom -> root cause -> exact fix -> verification`) into the matching shelf and `000` triage table.
4. **Never Fabricate Details:** Only record binary offsets, opcodes, struct fields, and API signatures directly observed in decomp/recomp/toolchain source or runtime logs, and never write into read-only `reference_library/`.
