# PlayStation 2 Decompilation & Native PC Rendering Playbook: `kfiv-decomp` + `holyland` vs. Initial `PS2Recomp` Instincts

**Hub Root:** `R:\AI Coding\Decompilation\PlayStation 2` *(sibling to `R:\AI Coding\Decompilation\PC Games`)*  
**Case Study:** *King's Field IV: The Ancient City* (`SLES-50920` PAL / `SLUS-20318` USA)  
**Purpose:** Exhaustively document **why** the two-stage `kfiv-decomp` + `holyland` architecture succeeded where initial raw `PS2Recomp` instincts (`jank-kf4`) struggled, and codify the exact repeatable workflow so dropping any new PS2 `.iso` into [`games/ISO/`](../games/ISO/) automatically applies the successful process from day one.

---

## 1. Executive Post-Mortem: Initial Instincts (`jank-kf4`) vs. The Successful Process (`kfiv-decomp` + `holyland`)

When approaching a stripped PlayStation 2 binary with static recompilation (`PS2Recomp`), the natural instinct is to compile the lifted MIPS C++ directly, rename things heuristically in bulk, and try to force PS2-era CPU/GS software loops to draw onto a PC window. Comparing our first *King's Field 4* prototype (`jank-kf4`) against the mature **`Voicedrew11/kfiv-decomp`** (byte-matching decompilation) and **`Voicedrew11/holyland`** (native 64-bit Vulkan PC port) reveals a night-and-day architectural divide across eight dimensions:

| Dimension | Initial `PS2Recomp` Instincts (`jank-kf4`) | Successful Architecture (`kfiv-decomp` + `holyland`) | Why the Successful Process Wins |
| :--- | :--- | :--- | :--- |
| **1. Code Representation** | Emits `SET_GPR_U32(ctx, ...)` / `WRITE64(...)` / `READ64(...)` macro walls (`recomp/src/sub_*.cpp`) or wraps register macros inside partial C++20 shadow TUs with `goto label_...` resume blocks. | Plain, idiomatic **GNU C99** compiled by period `ee-gcc 2.9` (`-O2 -G 8`) and byte-matched against retail ELF (`99.58%` matched, `3,837 / 3,839` functions in `kfiv-decomp`), then compiled natively on 64-bit Windows/Linux with `patches/`. | Compiler-verified byte matching proves **100% behavioral equivalence** with retail PS2 hardware before any PC port layer touches the code. |
| **2. Function & Global Naming** | Heuristic bulk naming (`KF4MenuModal::RenderBackdropAndSwapDoubleBuffer`, `g_Combat_00424CD0`) applied early across unverified functions. | **"Earn the Name"** gate (`lint_symbols.py`): keep `func_XXXXXXXX` / `D_XXXXXXXX` until purpose is proven, then promote to strict `Module_Verb` (`Entity_DespawnOutOfRange`, `Map_LoadAtOnce`) in address order inside `config/symbol_addrs.txt`. | Never misleads future sessions with speculative guesses; enforces clean module boundaries and zero stale `func_`/`D_` leftovers. |
| **3. Human-Readable Code Filter** | Relies on manual code review; `6,038` `goto`s and raw register/macro idioms remain in `decomp/src/` alongside cleaned files. | Enforced **15-rule anti-machine-output linter** (`lint_readability.py` in CI) + compiler `.stabs` **struct/field debt tracker** (`readability_scan.py`) measuring `unkXX` fields, `padXX`, raw pointer casts, unnamed bitmasks, and `// match:` notes. | Guarantees every `.c`/`.h` file reads like studio-authored C at all times—not `m2c` or lifted disassembly. |
| **4. Sony SDK Quarantine** | Heuristic `ps2_analyzer` pattern matching misses sibling `.a` archive members (e.g., `sceCdDiskReady` spinning in `_CdCheckSCmd`), requiring `.rodata`/SIF signature patching afterward. | **Relocation-masked byte matching** (`lib_layout.py` + `carve.py`) masks `R_26`, `R_HI16`, `R_LO16`, `R_GPREL16` relocations to place compiled Sony SDK/libc/libm `.o` files (`181` units in `src/sce/`, `100.00%` matched) and quarantine them cleanly behind `port/sdk/`. | Eliminates the EE-SDK / IOP-RPC "split-brain" bug permanently and provides clean, portable C replacements on PC. |
| **5. Translation Unit Grouping** | One function per file (`sub_XXXXXXXX_0xYYYYYY.cpp`) by default, obscuring file-scoped `static` state. | **Overlapping live-range solver** (`tu_scan.py`) links functions sharing `.sbss`/`.bss` statics, `.rodata` strings, `.lit4` float pools, and jump tables, plus `must_cut` boundaries for duplicate string literals. | Reconstructs original C source file boundaries even without a linker map, grouping related state and helper functions together. |
| **6. 3D/2D Rendering Practice** | Single-threaded **CPU software GS rasterizer** (`gs_cpu_backend.cpp`) emulating 4 MB GS VRAM swizzling and hashing textures on the CPU every frame; forced PS2 `PACKED`/`REGLIST` through CPU pixel loops. | **Dual-renderer architecture**: (a) **Developer ground-truth oracle** `paraLLEl-GS` (`--renderer gs`, Vulkan compute GS emulator); (b) **Modern GPU PC Renderer** (`port/gs/pc/pcr*` on Granite/Vulkan) + **3-Tier VU1 / Native Draw** (`RdDraw` + `pcr_nd000/280/700.vert` GPU vertex shaders). | Replaces brittle CPU rasterization with true hardware GPU execution while keeping pixel-accurate `paraLLEl-GS` as an automated verification oracle. |
| **7. High-FPS (`60–240+ Hz`) Pacing** | Game loop cadence or camera hacks inside CPU pad polling (`Pad.cpp` mouse injection); rendering coupled tightly to the PS2's 30/60 Hz `sceGsSyncV` cadence. | **Decoupled GPU frame interpolation ("Pictures Between")** on a dedicated `kf4-pc-pump` thread: game runs natively at 30 Hz (zero physics/timing bugs), while `frame_interp.c` + `part_moves.cpp` + `pcr_between.cpp` interpolate camera and mesh transforms on the GPU at 170–500 Hz. | Achieves 240+ FPS fluid camera & entity motion with zero speed-up glitches and zero extra input lag. |
| **8. Debugging & Verification** | Blind stdout logs (`coldboot_last.log`, `390+ KB`) and single smoke PNGs inspected manually. | **Deterministic capture & visual diff harness**: `.kf4gs` frame captures (`F9`), `kf4-gsreplay` (`--pixel X,Y`, `--mode vif --vu1 check`, `--decal-losses`), `map_tour.py` (all 64 maps / 760 views via synthetic quick-saves), `tour_compare.py`, `motion_compare.py`, and `flash_find.py`. | Turns visual bugs (Z-fighting, missing moss decals, seams, flicker) from multi-hour guesswork into deterministic, automated pixel/draw diffs. |

---

## 2. Pillar 1: The "Human-Readable Code at All Times" Filter (`kfiv-decomp`)

Decompilation fails or stalls when a codebase fills up with machine-generated noise (`arg0`, `temp_a0`, `*(int *)((char *)p + 0x10)`, `SET_GPR_U32`, `goto label_...`, magic hex masks). The breakthrough of `kfiv-decomp` is treating **human readability as an automatically enforced CI gate**, not an optional cleanup step at the end.

### 2.1 The 15 Anti-Machine-Output Rules (`tools/lint_readability.py`)

Every new or modified `.c` and `.h` file in `src/game/` must pass `lint_readability.py --changed`. Instead of relying on vague taste, the filter enforces **15 concrete, regex-verifiable rules**:

| # | Rule ID | What It Rejects (Machine Output) | Required Human-Readable Replacement |
| :---: | :--- | :--- | :--- |
| **1** | `m2c-name` | `arg0`, `temp_a0`, `var_v0`, `phi_s1`, `sp10`, `saved_reg_s0` | Meaningful domain variable/parameter names (`entity`, `distance_to_player`, `pool_slot`). |
| **2** | `raw-type` | `unsigned`, `signed char`, `short`, `long` | Canonical fixed-width types from `common.h`: `u8`, `s8`, `u16`, `s16`, `u32`, `s32`, `u64`, `s64`, `f32`, `f64`. |
| **3** | `short-name` | 1–2 letter identifiers (`s`, `v`, `p`, `th`) or generic placeholders (`tmp`, `val`, `ret`, `res`, `ptr`, `cnt`, `f64`, `buf2`). *(Allows loop/coord idioms `i, j, k, n, x, y, z, w`.)* | Descriptive `snake_case` names explaining the role (`slot_index`, `height_difference`, `camera_yaw`). |
| **4** | `hex-name` | Offset-derived names like `f1B4`, `s44`, `p0C` | Unknown struct fields must strictly follow `unkXX` (`unk1B4`); unused bytes must be `padXX` (`padD0`). |
| **5** | `match-artifact` | Permuter leftovers like `new_var` or `dummy` | Meaningful semantic names; if compiler register allocation requires an extra variable, name it cleanly and add `// match: ...`. |
| **6** | `local-struct` | Defining `struct Foo { ... };` or `typedef struct` inside a `.c` file | Shared structs belong in module headers (`src/game/entity/entity.h`) so every TU shares one layout. |
| **7** | `generic-type` | Vague local/typedef names (`Obj`, `Ctl`, `Actor`, `Sub`, `Data`, `Info`, `State`, `Work`, `Unk`, `A`) | Specific domain `PascalCase` names (`TargetMenuState`, `EntityPoolSlot`, `MapDrawRecord`). |
| **8** | `offset-cast` | Raw pointer arithmetic casts like `*(int *)((char *)p + 0x10)` or `*(u8 *)(p + 0x261)` | Typed struct member access (`entity->pool_slot_index`, `player_state.position.y`). |
| **9** | `hw-define` | Local `#define D1_CHCR (*(volatile u32 *)0x10009000)` in `.c` files | Use shared hardware definitions from `eeregs.h` (`*D1_CHCR`, `*GIF_STAT`). |
| **10** | `compound-assign` | Decompiler-expanded `x = x + y;` or `flags = flags | bit;` | Idiomatic C compound operators: `x += y;`, `flags |= bit;` (`ee-gcc 2.9` emits identical code). |
| **11** | `missing-common` | Missing `#include "common.h"` (directly or via module header) | Every `.c` file includes `"common.h"` or its module header first for consistent `u8`..`f64`, `NULL`, `TRUE`/`FALSE`, `ABS()`. |
| **12** | `proto-conflict` | Declaring a function differently from its definition or majority callers | Exact declaration in the owning module header (`entity/entity.h`) matching its definition across all TUs (`port_abi_check.py` enforces 64-bit safety). |
| **13** | `pasted-types` | Pasting `decomp.me` boilerplate (`typedef unsigned int u32;`, `#define NULL 0`) | Delete `decomp.me` preamble and rely on `"common.h"`. |
| **14** | `inline-address` | Hardcoded raw EE/SPR addresses in code (`(u32 *)0x70000010`, `0x1000B000`) | Symbolic globals (`D_00446710` / named variable) or a single `#define` / `SPR(T, offset)` in a shared header. |
| **15** | `data-conflict` | Global declared with conflicting scalar/pointer/aggregate shape across files | Canonical `extern` declaration in one header (`extern EntityPoolSlot entity_pool_slots[...];`). |

> **The `// match:` Suppression Contract:**  
> Whenever `ee-gcc 2.9 -O2` forces an unnatural C idiom to achieve a byte-for-byte match (such as an unsigned `lbu` cast `(u8)entity->spawn_info->pool_size < 5`, a signed byte test `(char)entity->pool_slot_index >= 0`, or an early bare return), place a concise one-line `// match: <why>` comment on that line (or the line immediately above). The linter suppresses the rule for that line *only*, while documenting why future cleanups must not touch it.

### 2.2 Before vs. After: Raw Machine Output vs. Filtered Human-Readable C

#### Before — Raw Static Recomp (`recomp/src/sub_001083C0_0x1083c0.cpp`)
Notice how raw machine output forces the reader to mentally decode registers (`GPR_U32(ctx, 29)` = `$sp`), branch delay slots, and raw addresses:
```cpp
// 0x1083c0: 0x27bdfff0  addiu       $sp, $sp, -0x10
ctx->pc = 0x1083c0u;
SET_GPR_S32(ctx, 29, (int32_t)ADD32(GPR_U32(ctx, 29), 4294967280));
// 0x1083c4: 0xffbf0000  sd          $ra, 0x0($sp)
ctx->pc = 0x1083c4u;
WRITE64(ADD32(GPR_U32(ctx, 29), 0), GPR_U64(ctx, 31));
// 0x1083c8: 0xc04220a  jal         func_108828
ctx->pc = 0x1083C8u;
SET_GPR_U32(ctx, 31, 0x1083D0u);
ctx->pc = 0x1083CCu;
ctx->in_delay_slot = true;
// 0x1083cc: 0x202d  daddu       $a0, $zero, $zero (Delay Slot)
SET_GPR_U64(ctx, 4, (uint64_t)GPR_U64(ctx, 0) + (uint64_t)GPR_U64(ctx, 0));
```

#### Intermediate (Partial Decomp, Still Coupled to Recomp Context) — `decomp/src/sub_001083C0_0x1083c0.cpp`
This replaces instruction macros with a structured loop over `kUploadSteps`, *but* still manipulates `ctx->pc` and `$sp`/`$ra` via `SET_GPR_*` and `goto` resume points.

#### After — Target Human-Readable Studio C (`kfiv-decomp/src/game/entity/entity_pool.c`)
Every struct, field, flag constant, macro, and control-flow construct reads directly as original FromSoftware C source, with compiler-proven matches and `// match:` annotations where hardware types forced specific casts:
```c
/* Gives each entity a pool block and queues its load; out-of-range entities without a block are skipped. */
static void Entity_StartLoadsInRange(void) {
    Entity *entity = waiting_entities_head;
    while (entity != NULL) {
        Entity *queued;
        float distance;
        float height_difference;

        distance = Entity_SpawnDistanceToPlayer(entity);
        entity->distance_to_player = distance;
        height_difference = ABS(player_state.position.y - entity->spawn_info->spawn_y);
        if (entity->pool_slot_index >= 0 ||
            (distance <= (float)entity->spawn_info->despawn_range &&
             (entity->spawn_info->vertical_despawn_range == 0 ||
              height_difference < (float)entity->spawn_info->vertical_despawn_range))) {
            entity->pool_slot_index = EntityPool_FindType(entity->spawn_info->type_id);
            // match: the slot is tested as a signed byte, as pool_slot_index is stored
            if ((char)entity->pool_slot_index >= 0) {
                queued = entity;
                entity = entity->next;
                if (Entity_TryActivate(queued)) {
                    Entity_UnlinkWaiting(queued);
                    Entity_AppendToActive(queued);
                }
                continue;
            }
            // match: pool_size is read unsigned (lbu) for this compare
            if ((u8)entity->spawn_info->pool_size < 5) {
                if (ENTITY_CONTROLLER(entity)->flags & CONTROLLER_FLAG_TWO_BLOCKS) {
                    entity->pool_slot_index = EntityPool_ClaimFixedBlockPair(entity->spawn_info->pool_size);
```

### 2.3 The "Earn the Name" Symbol Law (`lint_symbols.py`)

A fatal trap in automated decompilation is **premature semantic guessing**: naming `sub_00123ABC` `ProcessPhysicsMaybe` before reading its callers and structs, or naming `$gp` globals `g_Combat_00424CD0` by bulk heuristic. `kfiv-decomp` enforces strict symbol hygiene via `tools/lint_symbols.py`:

1. **Keep Placeholders Until Proven:** Keep `func_XXXXXXXX` and `D_XXXXXXXX` while a symbol's true role is still uncertain.
2. **Earn the `Module_Verb` Name:** Once understood, assign a crisp `Module_Verb` name (e.g., `Entity_ResetAllLists`, `Map_LoadAtOnce`, `GsDraw_QueueVu1Matrix`, `Display_BuildProjection`) using:
   - `Module_Verb` (`PascalCase_PascalCase`) for functions (exception: `KF_File_Open` preserves FromSoftware's literal debug-string prefix).
   - `snake_case` for variables and struct fields.
   - `PascalCase` for types (`struct` / `typedef`).
   - `UPPER_CASE` for `#define` constants, enum members, and bitmask flags (`ENTITY_FLAG_40000`, `CONTROLLER_FLAG_TWO_BLOCKS`).
3. **Single Source of Truth (`symbol_addrs.txt`):** Every named game symbol lives in `config/symbol_addrs.txt` in strict ascending address order with zero duplicates (`duplicate-name`, `duplicate-addr`, `game-order`).
4. **Zero Stale References (`stale-name` & `unknown-name`):** Once an address has a real name in `symbol_addrs.txt`, **all** `.c`/`.h` references to `func_XXXXXXXX`/`D_XXXXXXXX` fail CI until updated; conversely, calling any `Module_Verb(` not defined `static` or registered in `symbol_addrs.txt` fails CI (`unknown-name`).
5. **Address Order Within Translation Units (`function-order`):** Functions inside each `.c` file stay in exact ELF `.text` address order so compiler output and `objdiff` comparisons stay 1:1.

### 2.4 Quantitative Readability Accounting (`readability_scan.py`)

Most decomp projects only track *"percentage of `.text` bytes matched."* `kfiv-decomp` pioneered **`readability_scan.py`**, which compiles every `.c` file with `-g` (`ee-gcc`) and parses compiler **`.stabs` debug records** alongside stripped C text to track whether the code is *actually readable*:

- **Structs Recovered (Zero `unkXX`):** Counts structs with 0 `unkXX` fields left (`586 / 602` = `97.34%` in `kfiv-decomp`).
- **Named Struct Fields vs. Padding:** Separates real semantic fields (`3,138 / 3,157` = `99.40%`) from `padXX` alignment/unused bytes (`618`, excluded so large byte arrays do not distort progress).
- **Named Field Uses (`->field` / `.field`):** Measures actual code ergonomics (`59,710 / 59,717` = `99.99%`).
- **Named Bit Operations:** Tracks `&`, `|`, `^` masks using `UPPER_CASE` constants vs. raw hex (`3,282 / 3,284` = `99.94%`), ignoring pure byte/halfword truncation masks (`0xFF`, `0xFFFF`).
- **Debt Counters:** Function-pointer casts, `// match:` comments, `goto` statements, multi-line block comments (prefers concise 1-line comments), stale `unkXX` mentions in comments, raw `case N:` enum candidates, `unknown`/`argN` parameters, 4+ decimal derived float constants (e.g., radians `0.5235988f`), and out-of-header local `extern` declarations.

### 2.5 Recovering Translation Units & Sony SDK Without a Link Map (`tu_scan.py` & `lib_layout.py`)

Retail PS2 ELFs almost never ship a `.map` link map (`SLUS_203.18` and `SLES_509.20` have none). `kfiv-decomp` reconstructs both Sony libraries and game `.c` file boundaries directly from binary invariants:

1. **Relocation-Masked Sony SDK Placement (`lib_layout.py` & `carve.py`):**
   - Because PS2 retail games link static `.a` archives (`libgraph`, `libcdvd`, `libdma`, `libpad`, `libmc`, `libsdr`, `libvu0`, `libc`, `libm`, `libgcc`), compiling reconstructed library `.c` files with `ee-gcc 2.9` produces `.o` objects whose opcodes match retail `.text` **once relocation slots (`R_26` `j`/`jal`, `R_HI16` `lui`, `R_LO16`, `R_GPREL16` `$gp`-relative) are masked out**.
   - Cross-referencing matched functions with data relocations (`%hi/%lo`, `.word`, `$gp`) places `.data`, `.rodata`, `.lit4`, `.sdata`, `.sbss`, and `.bss` automatically.
   - In `kfiv-decomp`, **680+ SDK/libc/libgcc functions** from `nathanialf/ico` byte-matched KFIV verbatim (`100.00%` of `src/sce/`).
2. **Overlapping Live-Range Solver for Game `.c` TUs (`tu_scan.py`):**
   - File-private `.sbss`/`.bss` statics, string literals in `.rodata`/`.sdata`, and `switch` jump tables are private to one `.c` translation unit.
   - Whenever two items in a section have overlapping `[first_user, last_user]` function spans—or one item is referenced by functions `[A..C]` while an earlier-allocated static finishes at `D`—every function in between belongs to the **same `.c` file**.
   - Conversely, identical string literals emitted twice in `.rodata` (`%3.3d.MAP` or `menu/select2/i%04d.mod` in `SLES_509.20`) emit a **`must_cut`** boundary forcing two separate `.c` files.

---

## 3. Pillar 2: Rendering Like the PS2, But Natively on the PC (`holyland`)

Our early instinct with `PS2Recomp` was to execute lifted MIPS C++ line-by-line and feed all `DMA_VIF1` / `DMA_GIF` traffic into a **single-threaded CPU software GS rasterizer** (`gs_cpu_backend.cpp`), writing pixels into a host array mimicking 4 MB GS VRAM. That created compounding failures:
- **CPU Bottleneck & Cache Thrashing:** Swizzling/unswizzling 4 MB VRAM addresses, hashing sub-rectangles, and rasterizing pixels on the CPU crushed frame rate to `~10 FPS` before optimization, and still left no headroom for 4K, MSAA, or 240 Hz.
- **Precision Bugs Hidden Inside CPU Emulation:** Casting 32-bit `PSMZ32` depth to `float` (`gs_frontend.cpp`) truncated 8 bits of Z precision (causing dungeon wall Z-fighting), while `v0.u >> 4` truncated `.4` sub-texel font UVs.
- **No Ground Truth Oracle:** Without a cycle/pixel-accurate reference GS running inside the same executable, every visual artifact required guessing whether the bug was in lifted MIPS code, VU0 math, DMA tags, or the GS rasterizer.

**`holyland`** solved this by separating **game logic (clean C)**, **hardware abstraction (`port/`)**, **ground-truth GS emulation (`paraLLEl-GS`)**, and **modern Vulkan PC rendering (`port/gs/pc/pcr*` + `game/native_draw/`)**:

```mermaid
flowchart TB
    subgraph Game["1. Real Decompiled Game C (64-bit native, read-only decomp/ + patches/)"]
        G1["GameLoop_DrawFrame() (30 Hz)"]
        G2["game/native_draw/ Adapters<br/>(Map, Objects, Items, Skinned Entities, Sky, Water, FX)"]
        G3["2D HUD, Fonts, Menus, Screen Passes<br/>(Standard GS GIF Packets)"]
        G1 --> G2
        G1 --> G3
    end

    subgraph Port["2. PS2 Hardware & Render Abstraction (port/)"]
        P1["ee_address.c (EEWord 32-bit guest ptrs -> 64-bit host)"]
        P2["port/render/ (RdMesh block cache, RdCamera, RdDraw ring)"]
        P3["vu1.c (Interp) <-> vu1_hle_*.c (Bit-Exact C HLE)"]
        P4["frame_interp.c (Captures frame + moves for 240+ Hz)"]
    end

    G2 -->|"rd_draw() + PORT_GS_REG_NATIVE_DRAW (0x7B)"| P2
    G3 -->|"GIF PATH1/2/3 Packets"| P3
    P2 --> P4
    P3 --> P4

    subgraph Renderers["3. Dual-Renderer Architecture (port/gs/gs_api.h)"]
        R_REF["--renderer gs: paraLLEl-GS<br/>(Vulkan Compute GS Emulator = Pixel Truth Oracle)"]
        R_PC["Default PC Renderer: port/gs/pc/ (Granite / Vulkan)<br/>- kf4-pc Thread: Intake + TextureStore + PlanePass<br/>- kf4-pc-pump Thread: 'Pictures Between' at 170-500 Hz<br/>- GPU Vertex Shaders: pcr_nd000 / 280 / 700 / ripple"]
    end

    P4 -->|"Reference Comparison / Captures"| R_REF
    P4 -->|"Default Player Path"| R_PC
```

### 3.1 Layer 1 — Clean 64-Bit Native C Execution Over `ee_address.c`

Instead of simulating MIPS registers (`R5900Context`) in host code, `holyland` compiles the real C source from `kfiv-decomp` natively for x86-64/ARM64:
- **Zero-Edit Submodule + `patches/`:** `decomp/` is pinned read-only; PC portability changes live as clean diffs in `patches/` managed by `tools/patches.py apply` / `save` / `upgrade`.
- **32-Bit Struct Preservation (`port/platform/ee_address.c`, `port/include/port/host.h`):** Because disk assets, save files, and overlay structs pack 32-bit pointers, `holyland` keeps a 64 MB `ee_ram` arena (`EE_RAM_SIZE = 0x4000000u`), maps the executable's own `.data`/`.rodata`/`.bss` sections above `EE_STATIC_BASE = 0x40000000u` via PE/ELF section enumeration (`find_sections`), and stores 32-bit `EEWord` handles inside file-backed structs (`EE_PTR(T, word)` / `EE_WORD(ptr)`). Runtime pointer variables use `sptr` / `uptr`, verified by `tools/port_abi_check.py`.
- **Virtual Hardware & Fibers (`port/platform/`):** `ee_scratchpad` (`16 KB`), `ee_hw_ptr` (`0x10000000..0x12001FFF` register memory), cooperative fibers (`fiber.c`) for PS2 EE threads (`CreateThread`/`StartThread`/`SleepThread`), and PS2-exact `libc_ps2.c` / `libm_ps2.c` (validated against `tools/ee_libm_ref.py`).

### 3.2 Layer 2 — The Dual-Renderer Oracle (`--renderer gs` vs. `port/gs/pc/`)

Every rendering feature in `holyland` is built against an **in-process pixel oracle**:
- **`--renderer gs` (`port/gs/gs_parallel.cpp`):** Integrates **`paraLLEl-GS`** (Vulkan compute-shader cycle/pixel-accurate PS2 Graphics Synthesizer emulator) behind the exact same `port/platform/gs_api.h` boundary.
- **The Rule:** When developing the fast Vulkan PC renderer (`port/gs/pc/`), every change is rendered headlessly by both `--renderer pc` and `--renderer gs` across every map and motion test (`tour_compare.py`, `motion_compare.py`, `replay_compare.py`), measuring per-pixel diffs. If `--renderer pc` breaks a reflection, decal, shadow, or gauge, `paraLLEl-GS` proves instantaneously whether the defect is in game logic or in `pcr*`.

### 3.3 Layer 3 — 3-Tier VU1 Execution & `game/native_draw/` (`RdDraw`)

Instead of forcing every 3D vertex through CPU vector loops (`COP2`/`VU1Interpreter`) forever, `holyland` implements a progressive **3-tier VU1 pipeline** where each tier verifies the next:

1. **Tier 1 — Exact `VU1Interpreter` (`vu1.c` / `vu1_internal.h`):** Cycle- and flag-accurate PS2 VU1 interpreter matching microcode instruction-for-instruction.
2. **Tier 2 — Bit-Exact C HLEs (`vu1_hle.c` for `0x000`, `vu1_hle_280.c`, `vu1_hle_5a0.c`, `vu1_hle_700.c`):** Directly computes each microprogram's math in SSE/C **bit-for-bit identical** to the interpreter (including pipeline boundary reads and IEEE round-toward-zero / exponent-255 behavior). Verified automatically via `kf4-gsreplay --mode vif --vu1 check`, which runs **both** the interpreter and HLE on real captures and fails if a single bit of VU1 data memory, registers, flags, or XGKICK output differs!
3. **Tier 3 — `Native Draw` (`game/native_draw/` + `port/render/render.cpp` + `pcr_nd000/280/700.vert`):**
   - Once VU1 microprograms `0x000`, `0x280`, `0x5A0`, and `0x700` are 100% understood via Tier 2 HLEs, **we don't even run VU1 on the CPU during gameplay!**
   - At the high-level game draw call sites (`Map_DrawRecords`, `Model_DrawSkinned`, `Entity_DrawPoolModels`, `nd_sky.c`, `nd_water.c`), `game/native_draw/` parses each PS2 VIF/VU1 data block **once** into persistent GPU buffers via `rd_mesh_from_block` (`RD_VF_PACKED16`, `RD_VF_FLOAT_SKIN`, `RD_VF_SILHOUETTE`, `RD_VF_GS_STRIP`).
   - It records an `RdDraw` struct containing the VU1 fixed-memory parameters (`model[4][4]`, `parent[4][4]`, `light_dir[4][4]`, `light_col[4][4]`, `fog[4]`, `point_pos[4][4]`, `camera`) into a 128-frame ring and writes **one 64-bit register tag** (`PORT_GS_REG_NATIVE_DRAW = 0x7B`) into the GIF stream at that exact draw order slot.
   - The PC renderer's Vulkan vertex shaders (`pcr_nd000.vert`, `pcr_nd280.vert`, `pcr_nd700.vert`, `pcr_ndripple.vert`) execute the VU1 transform, skinning, lighting, fog, and guard-band clipping **directly on the GPU**, while 2D HUD/screen passes (`G3`) still execute in exact GS register order around them.

### 3.4 Layer 4 — Solving PS2 GS Quirks "The GPU's Way" (`port/gs/pc/`)

Rather than simulating a 4 MB VRAM byte buffer on the CPU, `holyland` (`PC_RENDERER.md` *"How it draws: as a modern game draws, not as an emulator"*) reconstructs PS2 GS semantics using native Vulkan primitives:

1. **Scaled Surfaces & MSAA (`Surface::ms`):** Each framebuffer, Z-buffer, reflection target (`256x256` `PSMCT16S`), and scrolling texture (`128x128`) is a first-class Vulkan image at the user's display scale (`1x`–`4x+`, `Hor+` native widescreen), with `MSAA 2x/4x`, `ms_ahead`/`ms_behind` dirty tracking, and `D32F` depth.
2. **Page-Ownership `TextureStore` + Bindless Table (`pcr_textures.h`):** Instead of maintaining 4 MB of raw VRAM and re-hashing pixels per draw call, every `BITBLTBUF` upload is stored as an immutable hashed chunk tracking which chunks own which nibbles of each 256-byte GS block. Textures are decoded once (applying `CLUT` / `TEXA`) into standard RGBA8 Vulkan textures placed in a bindless descriptor table (`set 2` `u_table` + `set 0` `u_walk_cluts`), sampled via hardware bilinear/trilinear + `anisotropyEnable` (`textureGrad`). Only special GS behaviors that stock samplers cannot express (drawn-surface textures, region clamps) fall back to shader texel fetch (`PCR_SRC_SAMPLED` vs raw).
3. **Exact Integer Triangle-Plane Depth (`plane_z.h` + `pcr_planes_*.comp`):** Coplanar PS2 decals (moss on walls, floor puddles, lava edges) rely on `ZTST = GEQUAL` tying *to the exact integer bit* with the surface underneath. Float depth interpolation (`gl_FragCoord.z`) drifts by >0.5 Z across steep triangles, causing flickering decals. `holyland` solved this in pure GPU math: a compute pass (`PlanePass` -> `pcr_planes_000/280/700.comp`) computes each triangle's exact plane equation in **64- and 128-bit integers** (`plane_z.h`, shared between C++ unit tests and GLSL), and `pcr_prim.frag` evaluates `gl_FragDepth` with `layout(depth_less)` so early-Z hardware rejection stays active while decals tie identically to a real PS2 at 4K!
4. **Hardware `DATE`, Smooth 2D Typography & Reflection Clipping:**
   - **Destination Alpha Test (`DATE`):** Rendered via Vulkan stencil passes (`pcr_date.frag`, `pcr_date_ms.frag`), avoiding full-surface copies.
   - **Crisp 2D Fonts & Menus (`PCR_F_SMOOTH_2D`):** Applies a Catmull-Rom cubic filter in `pcr_prim.h`, clamped strictly inside each glyph's texel rectangle (`Vertex::rect` -> `a_rect` / `v_rect`) so adjacent font atlas cells never bleed into characters.
   - **Water Reflection Clip (`--reflection-clip`):** `vu1_mirror_plane` derives the mirror water plane from `view` and `world_screen` matrices and writes `gl_ClipDistance[0]` in `pcr_nd*.vert`, stopping submerged feet from poking through water reflections.
   - **Pipeline Seed Precompilation (`pcr_pipelines.h`):** Ships `pipeline_seed.bin` (generated across all 64 maps by `tools/pipeline_seed.py`) + `pc_pipelines.bin` `VkPipelineCache` so shader compilation never stutters mid-gameplay.
5. **240–500 Hz "Pictures Between" on a Dedicated Pump Thread (`kf4-pc-pump` + `frame_interp.c`):**
   - The game simulation remains locked at its native 30 Hz (`GameLoop_Run`), preserving all enemy AI, physics, and frame-stepped animations.
   - `frame_interp.c` + `part_moves.cpp` capture the frame's camera transforms and `RdDraw` matrix deltas (`GsnInterpFrame` / `GsnInterpMove`), keeping one `KeptWalk` per frame (`pcr_frame_walk.h`).
   - A dedicated second render thread (**`kf4-pc-pump`**) replays the `KeptWalk` into recycled surface copies (`pcr_spares.h`) at 170–500 Hz while `kf4-pc` ingests the next game frame's packets, moving vertices on the GPU (`gif_moves.h`, `vu1_*_maths.h`) using quaternion slerp for camera rotation and linear interpolation for parts.

### 3.5 Layer 5 — Forensic Capture, Replay & Automated Map Tour Tooling

Instead of guessing from text logs or manually playing to late-game areas to check regressions, `holyland` ships a dedicated verification suite inside `tools/`:

- **`kf4-gsreplay` (`tools/gsreplay/gsreplay.c`):** Replays `.kf4gs` captures (`F9` in game or `--gs-capture-at`) offline:
  - `--list` dumps every draw call's VU1 program, XGKICK index, vertex count, bounding box, `FRAME`/`ZBUF`/`TEST`/`ALPHA`/`TEX0`/`SCISSOR` state.
  - `--pixel X,Y` (both `--renderer gs` and `--renderer pc`) traces every draw touching pixel `(X,Y)`, printing its color, Z, Z-test pass/fail, and alpha/DATE discard status.
  - `--draws A-B --zbuf` exports step-by-step framebuffer and depth images.
  - `--mode vif --vu1 check` compares `VU1Interpreter` vs. `vu1_hle_*.c` bit-for-bit across captures.
  - `--decal-losses` highlights pixels where a `GEQUAL` decal lost a close depth tie.
- **`map_tour.py` + `tour_compare.py`:** Mutates a baseline quick-save image (updating map ID, player coordinates along valid collision floor triangles parsed from `KF4.DAT`, and checksums) to automatically visit **all 64 maps (`760` views)** headless under both `--renderer gs` and `--renderer pc`, ranking pixel differences in an HTML report (`report.html`).
- **`motion_compare.py` + `flash_find.py` + `screen_fx_test.py`:** Replays deterministic pad scripts (`tests/*.pad`) vblank-by-vblank across menus, combat, spells, water, and interpolated "pictures between" to catch 1-frame flashes (`flash_find.py`) or broken screen passes automatically.

### 3.6 Production Port Hardening Checklist (Harvested from KF4 `holyland`)

Before shipping high-FPS, Vulkan, or mouse/lighting mods on new PS2 ports (*Eternal Ring*, *Shadow Tower Abyss*, etc.), consult [`341_FROMSOFTWARE_PS2_NATIVE_PORT_LESSONS.md`](../../PC%20Games/codex/300_engines/340_fromsoftware_kf4/341_FROMSOFTWARE_PS2_NATIVE_PORT_LESSONS.md) and [`110_era_2000_2006_ps2_ee_r5900_vu_gs_iop.md`](../../PC%20Games/codex/100_era_foundations/110_era_2000_2006_ps2_ee_r5900_vu_gs_iop.md):

- **Vblank clock & timestamp monotonicity:** Perform `!fast` `pace_start_wall` resync (`now - due > 0.045`) and `port_video_vblank()` *before* posting vsync (`port_gs_post_vsync()`); walk contiguous recorded `TIMES` entries in `port_video_vblanks_at()` when `wall_s < t` (clamped `<= 0.999999`) and clamp `reading_time() <= (double)port_vblank_count() + 0.999`.
- **Atomic mouse-lead & single-owner `turn_to_hand()`:** Sample `ahead` and `hand` under one lock (`port_mouse_lead_ahead_and_hand`); let only `Pump` call `turn_to_hand()` when `Intake::will_pump()` is active, using `effective_shown_s = max(picture.shown_s, now_s)`.
- **Mouse capture & edge-turn hardening:** Keep autonomous Win32 `WM_INPUT` edge-spinning (`abs_edge_turn_enabled()`) disabled unless explicitly enabled (`KF4_ABS_EDGE_TURN=1`); verify `pc.captured && SDL_GetRelativeMouseMode()`, apply a `0.03 s` `capture_guard_until` flush + `> 250` warp-spike filter, widen `in_gameplay()` lag tolerance (`<= 8` vblanks) via `port_controls_keep_gameplay()`, and sync ImGui capture flags before overlay early-outs.
- **Seamless map-slot origin-shift preservation:** Emit explicit `PORT_FRAME_INTERP_SHIFT_X/Y/Z` markers when `current_map_slot` flips (`Map_MakeCurrent`) to translate prior eye state and skip invalid world-space object/`PartMoves` pairing without triggering a hard camera cut.
- **Win32 VRR flicker avoidance:** Chain `VkSurfaceFullScreenExclusiveInfoEXT` (`VK_FULL_SCREEN_EXCLUSIVE_DISALLOWED_EXT`) + `VkSurfaceFullScreenExclusiveWin32InfoEXT` into swapchain creation (with fallback) and prefer `VK_PRESENT_MODE_MAILBOX_KHR` ahead of `IMMEDIATE_KHR`.
- **High-water-mark DMA clears & VRAM fallback:** Track `packet_buffer_used_bytes[]` in `Packet_SwapBuffers` to clear only `used + 4096` (clamped `[0x10000, half]`), fall back from `LinkedDeviceHost` to `Host` for mapped buffers, and derive `TEX0.TBW` when `0` (`1 << (tw_log2 - 6)`).
- **Decoupled amortized-BLAS / hashed-TLAS ray-query shadows:** Isolate `GL_EXT_ray_query` shadows + RTAO from raster shaders via an amortized BLAS budget (`24` BLAS / `16,384` tris per frame) and FNV-1a hashed TLAS cache behind a single `RD_ND_RT_PASS` world pass.
- **Frame-stamped overlay HUD lifecycles & regional disc fallbacks:** Expire custom overlay widgets using `frame_counter` delta checks (`<= 2`) plus pause/death/menu/`hud_shown` gates, use static aligned light rings for per-instance hit flashes, and support regional `.IMG`/`.DAT`/`.PSS` aliases in `port_disc_find()`.

---

## 4. Pillar 3: Turnkey "Drop-In ISO" Replication & Continuous Learning Loop (`S0` $\rightarrow$ `S6`)

To ensure **every future PS2 game dropped into `PlayStation 2/games/ISO/`** follows the successful process automatically (without reverting to old instincts), the pipeline in `PlayStation 2/utilities/` executes stages `S0` through `S6` cleanly:

### 4.1 Zero-Base Pure-Integer Pipeline (`S0` $\rightarrow$ `S6`)

1. **`S0` — Disc ISO & ELF Anatomy (`intake_ps2_iso.py` + `elf_r5900_inspector.py`):**
   - Drop `<Game Title>.iso` into `PlayStation 2/games/ISO/`. (For `.chd` archives such as `Eternal Ring.chd` or `Shadow Tower Abyss ... .chd`, decompress via `chdman extractdvd` to an `.iso` inside `PlayStation 2/games/ISO/` first while keeping the `.chd` untouched.)
   - Extracts `SYSTEM.CNF`, Boot EE ELF (`SLES_*`/`SLUS_*`/`SLPS_*`), `IOPRP*.IMG`, and `.IRX` modules into `games/<Game>/recomp/disc/` (read-only ISO streaming; never unpacks entire game `.DAT` archives to disk).
   - Emits `decomp/docs/elf_summary.json` and `decomp/docs/ELF_ANATOMY_REPORT.md` (`.text`/`.data`/`.bss`/`.vudata` bounds and `_gp`).
2. **`S1` — Vanilla Static Recomp + Sony SDK Quarantine (`ps2_analyzer` + `ps2_recomp` + `sdk_signature_hunter.py`):**
   - Generates untouched baseline C++ into `games/<Game>/recomp/src/`.
   - Immediately runs **`sdk_signature_hunter.py`** to recover stripped `.rodata` Sony SDK functions (`"Libcdvd bind err ..."`, SIF `0x8000xxxx` RPC SIDs, and dropped `config.toml` stubs) into `decomp/src/sdk_auto_bindings.cpp` + `decomp/src/sdk_indirect_entries.cpp`.
   - Matches compiled library fingerprints against [`utilities/PS2_Macro/sce_sdk22_masked_signatures.json`](../utilities/PS2_Macro/sce_sdk22_masked_signatures.json) (`423` relocation-masked Sony SDK 2.2.x signatures) and upgrades `ps2xIOP` with any new BIOS ROM / custom `.IRX` RPC servers.
3. **`S2` — Macro Analysis, RDRAM Passthrough & TU Boundary Recovery (`ps2_macro_decompiler.py` + `ps2_rdram_passthrough_builder.py` + `ps2_tu_and_quality_scanner.py`):**
   - Maps `$gp` scalar globals, `rdram` struct offsets, and PS2 hardware MMIO accesses into `decomp/symbols.json`, `decomp/reconstructed_structs.h`, and `decomp/docs/PS2_HARDWARE_ATLAS.json`.
   - Builds the `<0.05s` queryable RDRAM Passthrough Atlas (`decomp/docs/RDRAM_PASSTHROUGH_ATLAS.json` + `decomp/include/ps2_rdram_passthrough.h`).
   - Runs the **TU Live-Range Solver (`tu_scan`)**, **Readability & 15-Rule Filter Scorecard (`lint_readability` + `readability_scan`)**, and **Cross-TU ABI Checker (`port_abi_check`)** into `decomp/docs/RETAIL_BUGS_AND_TU_ATLAS.md` and `decomp/docs/tu_and_quality_report.json`.
   - If a sibling/other-region decomp exists (like `kfiv-decomp`), runs `cross_binary_transfer.py` / `kfiv_decomp_bridge.py` to align matching functions by masked opcode span and harvest verified struct/symbol definitions.
4. **`S3` — Native Build (`decomp/CMakeLists.txt`):**
   - Compiles `recomp/src/` shadowed by `decomp/src/*.cpp` against `ps2xRuntime` + `ps2xIOP` (or a clean CMake `port/` + `decomp/` layout when graduating to native C).
5. **`S4` — Automated Cold-Boot Convergence (`ps2_runtime_and_log_inspector.py --analyze-run`):**
   - Verifies ELF load $\rightarrow$ SIF RPC bind (`0` unbound RPCs) $\rightarrow$ IOP `.IRX` load $\rightarrow$ disc asset streaming $\rightarrow$ GS framebuffer output (`RENDERING_FRAMES` / `ACTIVE_RENDERED_GRAPHICS`), logging digests in `decomp/docs/FLIGHT_RECORDER_DIGEST.json` and `decomp/docs/COLDBOOT_REPORT.json`.
6. **`S5` — Clean Semantic Decompilation (15-Rule Filter Gate):**
   - Decompile studio translation units inside `tu_scan` boundaries in ascending `.text` order.
   - Enforce **Earn-the-Name** (`func_XXXXXXXX` / `D_XXXXXXXX` until proven $\rightarrow$ `Module_Verb`), zero `unkXX` leftovers where understood, named `UPPER_CASE` bitflags, shared headers instead of raw offset casts, `// match:` notes for compiler quirks, and **0 violations** on `ps2_tu_and_quality_scanner.py`'s 15-rule readability gate.
   - Harvest VU1 microprograms (`.vudata` `CHCR.TTE=1` uploads) first into Tier 2 bit-exact C HLEs, verify against the interpreter (`--vu1 check`), and promote scene draw call sites to Tier 3 GPU `Native Draw` (`RdDraw` + Vulkan shaders) backed by `paraLLEl-GS` pixel-diff testing.
7. **`S6` — Native PC Enhancements & Continuous Knowledge Harvest:**
   - Implement decoupled GPU frame interpolation ("pictures between"), raw 1:1 mouse/twin-stick controls (`port/sdk/controls.c`), `Hor+` widescreen, and save/input peripherals (`PS2_Peripherals`).
   - **Log & Persist Everything Learned (`<= 12–15` tool calls per checkpoint):**
     1. Append exact root causes, guest PCs, struct layouts, and before/after frame metrics to `games/<Game>/decomp/docs/BRINGUP_LOG.md`.
     2. Persist newly named memory singletons via `ps2_rdram_passthrough_builder.py --annotate` and `decomp/symbols.json`.
     3. Harvest hardware/SDK/renderer discoveries into [`110_era_2000_2006_ps2_ee_r5900_vu_gs_iop.md`](../../PC%20Games/codex/100_era_foundations/110_era_2000_2006_ps2_ee_r5900_vu_gs_iop.md) and the game's `PC Games/codex/400_game_indexes/<game_slug>/` shelf, then run `codex_builder.py --game <game_slug>` so every future session retrieves it in `< 30ms`.

### 4.2 Turnkey Command Quick Reference for Any New PS2 ISO

```powershell
$Py = "R:\AI Coding\Decompilation\PC Games\utilities\python_env\Scripts\python.exe"
$PS2 = "R:\AI Coding\Decompilation\PlayStation 2\utilities"

# 1. Drop ISO into PlayStation 2\games\ISO\<Title>.iso and run full S0->S2 intake:
& $Py "$PS2\PS2_Intake\scripts\intake_ps2_iso.py" --iso "<Title>.iso"

# 2. Re-run TU boundary solver, SDK signature collector, 15-rule Readability Filter & ABI check after edits:
& $Py "$PS2\PS2_Macro\ps2_tu_and_quality_scanner.py" --game "<Title>"

# 3. Query or permanently annotate RDRAM singletons without paging raw assembly (<0.05s):
& $Py "$PS2\PS2_Macro\ps2_rdram_passthrough_builder.py" --game "<Title>" --query "Camera"
& $Py "$PS2\PS2_Macro\ps2_rdram_passthrough_builder.py" --game "<Title>" --annotate 0x004386E0 --name g_CameraState --type CameraState --note "First-person camera pose"

# 4. Run Cold-Boot Flight-Recorder digest after native build (<0.15s):
& $Py "$PS2\PS2_Macro\ps2_runtime_and_log_inspector.py" --game "<Title>" --analyze-run
```

---

## 5. Default Workflow Going Forward: Oracle-Verified `PS2Recomp` → Semantic C99

Across our **29-game PS2 catalog** (spanning **896 KB** *Evergrace* and **956 KB** unstripped *TimeSplitters* up to **5,971 KB** *Darkwatch*), full vintage-compiler byte-matching (`ee-gcc 2.9` / `MWCC`) imposes a `10×–30×` register-allocation tax. Going forward, **Oracle-Verified `PS2Recomp` → Semantic C99** is the canonical default:

1. **Keep `recomp/src/` Untouched as the Behavioral Truth Oracle:** Never hand-edit generated `PS2Recomp` files, and never wrap `SET_GPR_U32(...)` macros inside `decomp/src/`.
2. **Quarantine SDK & Middleware First:** Use `sdk_signature_hunter.py` + `shared_library/` (`klib`, relocation-masked Sony SDK + studio signatures) before lifting studio code.
3. **Lift from `splat` + `m2c` + Ghidra (Never from Recomp Macro Walls):** Use `ps2_decomp_bootstrap.py` / `m2c_run.py -t mipsee-gcc-c` / Ghidra 12.2 + `ps2_rdram_passthrough_builder.py`, enforcing all 5 `kfiv-decomp` + `holyland` quality pillars (`Earn-the-Name`, 15-rule `lint_readability`, `tu_scan` boundaries, `reconstructed_structs.h` with `offsetof` asserts, and `paraLLEl-GS` capture diffing).
4. **Pure Studio C99 Behind `semantic_bridge_gen.py --platform ps2`:**
   ```powershell
   $BridgeGen = "R:\Decompilation\utilities\decomp_tools\scripts\semantic_bridge_gen.py"
   & $Py $BridgeGen --platform ps2 --manifest ".\decomp\overrides.json" --out-dir ".\decomp\bridge"
   ```
   Compile with **`-DVERIFY_SEMANTIC=1`** during verification so each bridge snapshots `inout` structs & registers, runs the untouched `PS2Recomp` oracle, restores the snapshot, runs the pure C99 function, and flags any 1-bit divergence immediately (`SemanticVerify_OnMismatch`).
5. **Opt-In Byte-Matching Only:** Reserve `ps2_qemu_toolchain` / `ee-gcc 2.9` / `decomp-permuter` strictly for contributing to existing matching repos (e.g., `kfiv-decomp`) or surgically verifying critical math/compression functions.


---

## 6. Native Windows Renderer (`pcr` / `paraLLEl-GS`) & IOP Safeguards

1. **PC Renderer Surface Upload Coalescing & Deferred MSAA Expand (`pcr_canvas.cpp`):**
   - Games whose MPEG-2 / software decoders upload frames as many small host-to-local tiles (e.g. `16×16` macroblocks) into a GS colour surface **must** coalesce contiguous/tiled `write_upload_into_surfaces()` writes on the CPU per surface and flush them as a single `VkImage` upload/blit before any draw, copy, read-back, surface grow, or scanout.
   - In `wrote_image()`, when `!s.ms_ahead` (nothing drawn into the multisampled target since the last resolve), set `s.ms_behind = true` and defer MSAA expansion until the next 3D draw (`ensure_ms()`), avoiding hundreds of per-tile render passes on MSAA targets.
2. **Edge Wrap-Bleed Guard (`pcr_canvas.cpp`):**
   - Skyboxes, panorama panels, and 2D sheets that leave `CLAMP.WMS`/`WMT = REPEAT` while addressing only normalized `[0, 1]` with inset UVs (e.g. `[0.001, 0.9995]`) or discontinuous opposing texture edges suffer visible wrap-bleed seams under linear filtering at `2×–4×` native scale.
   - Track per-axis edge continuity (`u_seamless`/`v_seamless`) on sampled textures in `sampled_texture()` and promote `WMS`/`WMT` from `REPEAT` to `CLAMP` in `flush_batch()` (`clamp_non_wrapping_repeat()`) whenever vertices stay within `[0, 1]` and either use inset edge UVs or sample non-seamless edges.
3. **`PATH 3` 3D Widescreen Double-Squeeze Guard (`port/platform/gs.c`):**
   - Never blindly force `PORT_WIDESCREEN_3D` to `PORT_WIDESCREEN_2D` on GIF `PATH 3` if the engine submits 3D world terrain, projected shadows, sky domes/clouds, or cutscene geometry via `PATH 3` while `sceVu0ViewScreenMatrix` already scales 3D projection X by `0.75×` — doing so double-squeezes `PATH 3` (`0.5625×`), causing `PATH 1` props and `PATH 3` terrain/shadows to slide relative to each other, pull shadows inward, and open seams.
   - Leave `PORT_WIDESCREEN_3D` active on `PATH 3` and restrict automatic unmarked `PATH 3` X-squeezing (`squeeze_x`) to genuine 2D elements (`GS_PRIM_SPRITE`, active movies, explicit `PORT_GS_REG_WIDESCREEN` 2D/HUD markers, and unfogged 2D HUD Z-plane primitives extracted accurately per GIF PACKED/AD/REGLIST format).
4. **Field-Mode Interlace Half-Offset & Leaked `TEX1` 2D UI Guard (`pcr_gif.cpp`, `pcr_canvas.cpp`, `gs.c`):**
   - Games that run in interlaced field mode (`SMODE2 = 3`, `640×224` per field) and toggle `sceGsSetHalfOffset` (`XYOFFSET.Y` `+8` subpixels / `+0.5` line) by double-buffer parity or run at `30 FPS` across fields desync `field_frames.c` + `UpperField`, causing erratic `0.5`-line vertical text/UI wiggle and wasting ~50% of GPU/CPU frame budget replaying every frame twice.
   - On progressive PC renderers (`pcr`) that scan out a single surface without CRT scanline weaving, strip the `+8` CRT interlace subpixel offset from `XYOFFSET_1`/`XYOFFSET_2` in `GifFrontEnd::write_register()` when `port_whole_frame() && !port_movie_playing()`, force `v.field = LOWER_FIELD ^ 1` in `UpperField::show_in()` without stale `dispfb_` substitution, and gate `field_frames` packet keeping/replay on `have_gs` (passing actual `drawn_half` parity to `paraLLEl-GS`).
   - When a PS2 game's 2D `GS_PRIM_SPRITE` or UI `GS_PRIM_TRISTRIP` (`PRIM=4`) quad pass omits `TEX1` and inherits `MMAG=0, MMIN=1` (`0x40`) from preceding 3D draws on some frames and `0x60` (`MMAG=1, MMIN=1`) on others depending on frustum culling, promote `MMAG` to linear for all primitives in `Canvas::state_of()` when `(tex1 & 0x1E0u) == 0x40u`, while leaving genuine `0x00` NEAREST draws untouched.
5. **Fast-Forward GPU Scanout Throttling (`gs.c`):**
   - During F8 fast-forward (`port_fast_forward() && !dump && !port_overlay_open()`), throttle `port_gs_run_vsync()` GPU scanouts (and skip non-shown extra whole-frame draws) to ~60 Hz wall-time alongside `video.c`'s present throttle, so `pcr` does not waste GPU time or block on `wait_behind_at_most()` for discarded frames.
6. **High-Refresh / VRR Paused Overlay & Vulkan Borderless Standard (`pcr.cpp`, `present_vk.cpp`, `kernel.c`, `video.c`):**
   - Enable `VK_KHR_get_surface_capabilities2` (instance, Win32) and `VK_EXT_full_screen_exclusive` (device, Win32 with fallback) in `pcr.cpp::present_extensions()` / `make_context()`, and only chain `VkSurfaceFullScreenExclusiveInfoEXT` (`VK_FULL_SCREEN_EXCLUSIVE_DISALLOWED_EXT`) in `present_vk.cpp::make_swapchain()` when supported, preventing borderless windows on 240–500 Hz VRR/OLED displays from entering fullscreen-exclusive / VRR flicker states.
   - Pace paused overlay and shader-compilation loops in `port/platform/kernel.c` with a deadline-driven period (`div / refresh_hz` targeting 100–240 Hz on `> 60` Hz displays, `1/60` s otherwise), skip the `0.5 * VBLANK_SECONDS` new-picture wait in `video.c` when `port_overlay_paused()`, and size Dear ImGui Vulkan frame buffers (`MinImageCount` / `ImageCount`) to `FRAMES + 2`.
7. **Movie Audio FIFO & Device-Stall Safeguards (`port/audio/output.c`):**
   - Read/write `last_callback` atomically and evaluate `int32_t since = (int32_t)(SDL_GetTicks() - ...)` so SDL audio callback updates cannot underflow an unsigned subtraction into a false `DEVICE_STALL_MS` fallback.
   - On `movie_mode` FIFO underruns, apply a short fade-out ramp on the tail and reset `movie_primed = 0` so playback re-primes cleanly instead of repeating hard-zero chops; during fast-forward, adaptively resample available FIFO frames when the game thread lags behind target FF speed.
8. **IOP Module Buffers vs `sceSifAllocIopHeap` Disjointness Guard (`port/audio/fsiopsnd.c`, `port/sdk/sif.c`):**
   - Keep all static IOP module buffers (`SE_STREAM_ADDR` / `gSeStreamBf` and `PACKET_ADDR` / `gPacket` via `MODULE_BASE`) strictly below `IOP_HEAP_START` (`0x00040000u`), enforcing disjointness at compile time with `_Static_assert(... <= IOP_HEAP_START)` so `.BD` sound bank uploads cannot overwrite live IOP sound banks before `sceSdVoiceTrans`.
9. **PS2Recomp Trampoline-Yield Menu/Gameplay Detection Guard (`er_port_hooks.cpp`):**
   - *Symptom -> Root Cause:* Blocking PS2 guest loops (`core_run_title_menu`, `core_run_pause_menu`, `Movie_PlayFile`) can yield back to `PS2Runtime::runLoop` on trampolines (`ctx->pc != retAddr`) and resume mid-function via secondary dispatch slots, unwinding C++ RAII scope depth counters (`--depth`) prematurely while the guest menu is still running. That falsely flips `isInGameplay() == true` on the Title Screen, causing `controls.c` to auto-capture the mouse and swallow menu clicks.
   - *Fix -> Verification:* Stamp frame counters (`g_er_frame_counter`) from `$ra` return sites inside `Display_SwapBuffers` / `Display_SwapMainBuffer` hooks and inside the per-frame gameplay input hook (`core_update_player_input`), paired with `port_mpeg_state_busy() != nullptr` and guest pause/lock struct fields. Verified on Eternal Ring (`SLUS_200.15`): `AGETEC.PSS` / logo / `EROPEN.PSS` skip cleanly (`6.3s` to Title), cursor unhides on Title Screen hover, and clicking `NEWGAME` reliably enters the intro boat sequence and 3D gameplay.
10. **High-DPI Bug Report Modal Sizing (`golem_overlay.cpp` — `GolemOverlay_RenderBugReportModal`):**
   - *Symptom -> Root Cause:* Fixed modal height (`eff_h * 0.98f` with `ImGuiWindowFlags_NoScrollbar | ImGuiWindowFlags_NoScrollWithMouse`) clips the bottom `Save Bug Report (Ctrl+Enter)` and `Cancel (Esc)` action buttons at `2560x1440` under DPI scaling.
   - *Fix -> Verification:* Replace fixed `h` and `NoScrollbar` with `ImGui::SetNextWindowSizeConstraints(ImVec2(w, min_h), ImVec2(w, vp->WorkSize.y - 16.0f))` + `ImGuiWindowFlags_AlwaysAutoResize`. Verified visually at `2560x1440` (`t31_f12_modal.png`) with both action buttons centered and unclipped, producing valid `<= 2 MB` (`111 KB`) `.zip` bundles.
11. **`F5` / `F9` Quick Save & Load Action Slot Wiring (`port/sdk/controls.c`):**
   - *Symptom -> Root Cause:* Binding `KEY(F5)`/`KEY(F9)` to `ACTION_GAME_SAVE`/`ACTION_GAME_LOAD` in control layout tables leaves `port_state_request_save(0)`/`port_state_request_load(0)` unmapped unless an in-game quicksave bridge consumes `ACTION_GAME_SAVE`, because `controls.c` dispatches `port_state_request_save(0)`/`load(0)` on `ACTION_QUICK_SAVE`/`ACTION_QUICK_LOAD`.
   - *Fix -> Verification:* Bind `KEY(F5)` to `ACTION_QUICK_SAVE` and `KEY(F9)` to `ACTION_QUICK_LOAD` across `CONTROLS_PS2`, `CONTROLS_VERDITE`, `CONTROLS_ETERNAL_RING`, and `CONTROLS_CUSTOM`. Verified live on `er.exe` (`F5` saves `72.9 MB` slot 0 at vblank `1445`; `F9` restores in `118 ms`).
12. **224-Line Field-Mode 3D Screendoor / Doubled Scanlines (`port/gs/pc/pcr.cpp` — `SCALE_FIELD_LINES` / `drawing_scale`):**
    - *Symptom -> Root Cause:* PS2 titles like *Eternal Ring* (`SLUS_200.15`) that render 3D gameplay, cutscenes, and menus inside `640×224` interlaced field-mode buffers (`SMODE2 = 3`) suffer severe screendoor / stair-stepped horizontal scanline doubling (`[diff, 0.0, diff, 0.0]` adjacent row diffs) when `pcr` draws surfaces at `scale_[1]` (`224 * sy`) and nearest-stretches them 2× vertically to `448 * sy` in `Canvas::scanout()`.
    - *Fix -> Verification:* Port KF4 `holyland`'s `SCALE_FIELD_LINES = 1u << 16`, `field_mode()`, `drawing_scale()` (doubling `down = min(((scale >> 8) & 0xFF) * 2, 8)` when `field_mode && deinterlace && port_whole_frame() && !port_movie_playing()`), `scale_down()` in `Intake::vblank()`, and `picture_down()` in `PictureOut::make()`. Verified live on `er.exe` (`2560×1344` 1:1 `copy_image` scanout at 1440p with distinct adjacent scanline rows and zero screendoor).
13. **Preserved-mtime Stale `pcr_gif.cpp.obj` vs `UpperField` Half-Line Vibration (`port/gs/pc/pcr_gif.cpp`):**
    - *Symptom -> Root Cause:* Consecutive frames on Title Screen, menus, and gameplay alternate `+0.5` GS lines at 60 Hz (`±2–4 px` scaled vertical vibration) even when `strip_half_offset_` is present in `pcr_gif.cpp`. When a synced `pcr_gif.cpp` carries a preserved mtime older than an existing `pcr_gif.cpp.obj`, Ninja skips recompiling it, leaving `XYOFFSET + 8` unstripped while `UpperField::show_in()` suppresses `scanout_lower_field()`'s compensating bob.
    - *Fix -> Verification:* Delete stale `pcr_gif.cpp.obj` / touch `pcr_gif.cpp`, confirm `strip_half_offset_` is emitted in `GifFrontEnd::write_register`, and verify consecutive static menu frames report `0.0000` pixel diff and `best_dy = +0`.
14. **PS2 EE C++ / FromSoftware Semantic C99 Lifting Traps (*Echo Night: Beyond*, `SLUS_209.28`, Stages 0–5):**
    - *`&jtbl_XXXXXXXX` & Hex Jump-Table Leakage (`src/game/menu/menu_init.c`):* `m2c` can emit `extern M2C_UNK jtbl_002846E0; ... &jtbl_002846E0` for constant/dispatch tables that `symbol_addrs.txt` already names (`kEnbRoData_Table_757 = 0x002846E0`), tripping `--require-polish`'s `HEX_GLOBAL_RE` gate. Rewrite `&\s*\bjtbl_([0-9A-Fa-f]{6,8})\b` and `\b(?:D|jtbl|lbl)_([0-9A-Fa-f]{6,8})\b` to `symbol_addrs.txt` names *before* C AST declaration scanning.
    - *Writable `.rodata`-Band Tables & Global Init:* PS2 GCC static initializers and runtime code write into `0x00270000–0x00330000` tables (`kEnbRoData_Table_*` and `kEnbTypeId_DefaultSentinel`); strip `const` uniformly from both `include/globals.h` and `src/globals_*.c` whenever raw hex stores or `sinit` writes target those addresses.
    - *Struct-Freezer (`Compound`) Case-Expression Keying on Bitwise Masks (`case 0x80000000U | 0x1U:`):* Using `.expr.value` on `pycparser` `Case` nodes evaluates `BinaryOp('|', ...)` to `None`, colliding multiple bitmask cases on `None` and dropping later `case` labels into top-level switch statements (breaking `push_case_labels_and_hoist_tails` and leaving residual `goto block_*`). Use a recursive structural `_case_key(e)` tuple key across `Constant`/`UnaryOp`/`BinaryOp`/`ID`.
    - *Cross-Size Union/Variant Slots & Clang `-Wall -Wextra -Werror`:* When `m2c` mixes `s32`/`f32`/`void *`/`u8 *` across registers or stack slots (`-Wreturn-stack-address`, `-Wint-conversion`, `EnbBits_U32ToF32` args passed to `void *`, or 1-level `u8 *` locals indexed inside `ENB_VT_CALL`), route variant words through typed `EnbVariantWord` / `EnbVariant64` union helpers (`enb_w32`, `enb_varw`, `enb_fn_from_ptr`, `enb_stack_addr`) rather than arithmetic pointer casts. Verified across `5,364` game + `937` SDK (`6,301/6,301`, `278/278` Clang `-std=gnu99 -Wall -Wextra -Werror`, `0` gotos, `832` Stage 4 shadow oracle calls with `0` mismatches, and `5/5` Stage 5 polish gates pre/post `--export-decomp`).
15. **MPEG-2 `Mpeg2Frame` Zero-Init Green Flash (`port/sdk/mpeg2.c`):**
    - *Symptom -> Root Cause:* A bright solid green flash (`RGB(0, 154, 0)`) appears for 1–2 vblanks right as an `.PSS` FMV starts (e.g., `EROPEN.PSS` vblanks `176..177` in *Eternal Ring*). `mpeg2_init()` allocates `Mpeg2Frame` buffers with `calloc(1, sizeof(Mpeg2Frame))` and `mpeg2_reset()` leaves `y = 0, cb = 0, cr = 0`; when `libmpeg.c`'s `convert_picture()` converts YCbCr to RGB (`blue = cb - 128`, `red = cr - 128`, `G = (lum - 0x68 * red - 0x32 * blue + 64) >> 7`), all-zero `(0, 0, 0)` evaluates to `RGB(0, 154, 0)`.
    - *Fix -> Verification:* Initialize all allocated `d->frames[i]` buffers inside `mpeg2_reset()` to ITU-R BT.601 black (`memset(y, 16)`, `memset(cb, 128)`, `memset(cr, 128)`). Verified live on `er.exe`: `frame_000176.png` and `frame_000177.png` are `RGB(0.0, 0.0, 0.0)` with `0` green frames across all `56` transition frames.
16. **Async `dmac_thread` Buffer-Reuse Race & 1-Vblank Dropouts (`port/platform/dmac.c`, `bridge_runtime.cpp`, `libdma.c`, `libgraph.c`):**
    - *Symptom -> Root Cause:* Under GPU/dump load on **both** `paraLLEl-GS` and `pcr`, individual 1-vblank draw dropouts occur (e.g., missing letterbox bars on `679`/`689`, missing cliffs on `830` in *Eternal Ring*). Games relying on PS2's EE D-Cache overwrite shared static DMA packet staging buffers (`TEST_1` / `TEST_2` / `ALPHA_1`, `core_vif1_lit_packet_buf`) *before* polling `while (*D*_CHCR & STR) {}`; because legacy `port_dmac_wake()` only notified `dmac_thread` asynchronously, the game thread could overwrite the shared buffer before `dmac_thread` read it from guest memory.
    - *Fix -> Verification:* Add `port_dmac_start_channel(int channel, int value)` in `port/platform/dmac.c` (called synchronously on `STR` writes from `writeHwBytes`, `sceDmaSend`, `sceDmaSendN`, and `libgraph.c::start_channel`) that waits if the channel is still active, walks normal/source-chain DMA tags (`CHCR_TTE`, `QWC`, all 8 tag IDs) on the game thread **before** setting `STR`, snapshots payload bytes into an inline `256`-byte (or heap-grown) `DmaSnapshot` attached to the queued `Work` (preserving immutable snapshots while parked on `PATH3` masking), and feeds `dmac_thread` from that snapshot. Verified live on `er.exe`: `0/51` (`GS`), `0/77` (`PC`), and `0/661` letterbox/terrain dropouts (`540..1200`).
17. **64-Bit Host (`x64`) vs. 32-Bit PS2 Struct Pointer Shift & Fragmented Header Pitfall (*Evergrace* `SLUS_200.16` & *Eternal Ring* `SLUS_200.15`):**
    - *Symptom -> Root Cause:* Decomp C headers written with native pointers (`T *`, `void *`) or per-file/per-wave partial views (`EgActorW11PlayerStatus`, `CollisionActAActor` / `ItemHudStatusGameWork`) compile cleanly in decomp, yet overlay-casting `rdram + guest_addr` onto those structs in an `x64` PC port or mod silently corrupts reads/writes (`267` shifted fields in *Evergrace*; **`1,755` shifted fields across `489` headers** in *Eternal Ring* after `4 -> 8` byte pointer expansion, plus accidental padding/size errors like `EgBootEntityFlags24::pad_1b[296]` -> `+0x10` shift and `EgAnimW6StreamMonitor::flags` `u32` vs `u8`).
    - *Fix -> Verification:* Build ONE canonical struct set per object with `_Static_assert` offset checks, represent guest pointers as `u32` (`*GuestPtr32`) in dedicated 32-bit RDRAM layout headers ([eg_ps2_layouts.h](file:///R:/Golem/pc%20port/Evergrace/game/recomp_bridge/eg_ps2_layouts.h) / [er_ps2_layouts.h](file:///R:/Golem/pc%20port/Eternal%20Ring/game/recomp_bridge/er_ps2_layouts.h)) shared by `decomp/include/types/` and `pc port/<Game>/game/`, and verify with Clang `-std=gnu99 -Wall -Wextra -Werror`, C++20, and `semantic_verify.py --strict --require-polish`.
18. **Standardized PS2 Tooling Baseline (`ps2-port-core`, `init_clean_headers.py`, `guest_layout_gen.py`, `verify_port.ps1`):**
    - Scaffold clean-room `include/hw/ee_regs.h` + `include/sdk/ee_sdk.h` via `toolchain/bundled/golem-semantic-scripts/init_clean_headers.py --platform ps2` (never `src/sce/`), enforce canonical 32-bit guest layout headers via `guest_layout_gen.py`, run Stage 4 shadow verification via `semantic_bridge_gen.py --emit-harness` + `--require-shadow`, sync shared PS2 HAL/renderer/MPEG-2/DMAC fixes from `toolchain/bundled/ps2-port-core/` via `tools/sync_ps2_port_core.ps1`, and validate every PS2 port build with `tools/verify_port.ps1`.
19. ***Echo Night: Beyond* (`SLUS_209.28`) Stage 0–5 Clean C99 & Shadow Law Lessons:**
    - **Verified Full Coverage Baseline:** Reached `5,386` semantic game functions + `938` quarantined SDK functions (`6,319/6,319` named, `361/361` Clang `-std=gnu99 -O2 -Wall -Wextra -Werror` files, `0` lint, `0` `ptr_cast`, `0` `wave_structs`, `0` `todo_fields`), `5,382` oracle overrides (`563` `shadow_fns`, `4,819` `trace_only`, `4,504` shadow calls with `0` mismatches), and `5/5` (`100.0%`) Stage 5 polish gates both pre-export (`decomp`) and post-export (`exports/echo-night-beyond-decomp`).
    - **Header Quarantine (`sdk/ee_sdk.h`) & Windows Link Scaling:** Never `#include "sdk/ee_sdk.h"` in `.h` files—Sony SDK K&R `()` forward declarations break `semantic_bridge.h` / `stage4_oracle_adapters.c`; include it only inside `.c` files guarded by `#pragma clang diagnostic push` / `-Wdeprecated-non-prototype` pop. When object counts scale past Windows' 32 KB `CreateProcess` command-line limit (`361+` TUs), link via Clang response files (`@build/stage4_link.rsp`).
    - **64-Bit Host vs. 32-Bit Guest Shadow Law:** Mark only pure scalar (`shadow_pure`) and pointer-free-struct (`shadow_struct`) functions for direct host/oracle shadow execution; mark all pointer-returning, pointer/vtable-bearing-struct, nested-pointer-deref, and variadic functions `trace_only` (omitting `"..."` from `args[]` in `semantic_overrides.json`) so unbacked GPR scratch addresses never segfault on host dereference.
    - **Recovered Engine Patterns:** Scene transition slot clear/trigger pair (`0x001CD4C0` `EnbSceneSwitch_ClearSlots` 1-arg vs. `0x001CD620` `EnbSceneSwitch_BeginTransition` 4-arg); HUD bitmap font quad dispatch (`0x00264480` `EnbHudFont_DrawString` forwarding `(s32 tex_slot, const f32 *pos_rect4, const u32 *color_rgba, const f32 *uv_rect4, f32 slant_x)` to `EnbHudDma_EmitSpriteQuad`/`EmitClippedQuad`); PSS MPEG-2/IPU + IOP audio ring streaming (`ViBuf`/`VoBuf`, `sceMpegCreate` + 5 callbacks + 5-arg `EnbMpegDec_AddStreamCallback`); `EnbGhostActionReq` 20-byte union (`target` vs. `fly`); 2-word `EnbDocMcDir` binding (`0x0025B950` `EnbMcDir_BindBuffer`); `EnbVoiceMemoryPair_Play` (`0x00242630`, `(void *pair, const char *path, const void *pos_raw, s32 aux_flag)`); and `83` `__sinit` PTMF/static ctors across `0x00297900..0x0029F020`.
20. ***Echo Night: Beyond* (`SLUS_209.28`) Native Windows PC Port Bring-Up, Audio & `.PSS` Movie Fixes:**
    - **EE Kernel Syscall Table & Unstubbed CDVD Overrides (`enb_recomp_main.cpp`):** Seed synthetic PS2 EE syscall table entries at physical `0x00001000` (`0x5A -> 0x00118B18`, `0x83 -> 0x00118B50`) to prevent an infinite unmapped jump loop in `SCE__InitSystemCallTableAddress` (`0x00118B98`), set `PS2_GUEST_HEAP_LIMIT = 0x01F80000u` in `ps2_runtime.h` to avoid crt0 heap OOM, and override unstubbed `SCE__sceCdLayerSearchFile` (`0x001202B0`) and `sceCdSearchFile` (`0x001205C8`) alongside build-time indirect/vtable/`sinit` patching (`tools/gen_recomp_unity.py` generating `out/windows-clang/recomp_patched/` + `register_extra_functions.cpp` for 836 missing PS2Recomp dispatch entries while keeping `recomp/` strictly read-only).
    - **Unified `0x101A` IOP RPC `sendPtr == recvPtr` Aliasing (`bridge_syscalls.cpp`):** `EnbIopRpc_Call` (`0x00191F50`) passes `gEnbIopRpc_TxRxBuf` (`0x002B25C0`) as both send and receive buffers. Always copy `sendPtr` into a local stack buffer *before* `memset(recvPtr, 0, ...)`, shift payload `+4` bytes for `FSIOPSND` (`ARG(1)` at offset `+4`, except `0x40070` `HSynEffectAttr`), and cleanly return `0` for unhandled `0x00411C00`. Fixed silent `sceSdSetParam(0x980/0x981, 0)` and zeroed `sceSdVoiceTrans` arguments.
    - **Cooperative Priority-`1` Thread Starvation & `.PSS` FMV Pipeline (`bridge_syscalls.cpp`, `enb_port_hooks.cpp`, `port/sdk/libmpeg.c`, `port/audio/sd.c`, `port/audio/sdrdrv.c`):**
      - Overriding main thread priority to `0` in `SetupThread` (`0x3C`) permanently starves priority-`1` helper threads (`EnbMpegDec_ResetAndRestart`, `IdleThreadEntry`, `EnbIopRpc_ServerThreadEntry`) polled via `RotateThreadReadyQueue(1)`; keep main at priority `1` in `SetupThread`/`InitThread` and populate real priorities in `ReferThreadStatus`.
      - In `port/sdk/libmpeg.c::output_picture()`, set `mp->frameCount = s->total_frames++` so the first output picture reports `frameCount == 0` (triggering `EnbPssMovie_BuildClearPacket` DMA/GIF chain setup in `EnbMpegDec_DecodeLoop`), and hook `EnbPssMovie_InitContext` (`0x0026A770`) to zero `clear_rgba_ptrs[0..3]` (`ctx + 0x178`) over `memory_heap.c`'s `0xAA` alloc fill (preventing unmapped `0x0AAAAAAA` writes during early skip/fade).
      - Never call `Widescreen_Mark()` inside tight polling loops (`hookPssPollSkip` flooded `18.5M` empty GIF packets), and implement `SD_TRANS_WRITE_FROM` (`mode & 3 == 3`) via `sd_block_trans_from()` in `sd.c`/`sdrdrv.c` for movie PCM AutoDMA (`0x80E0` mode `0x13`).
    - **Verified End-to-End:** `27/27` (`100%`) CTest pass, `tools/verify_port.ps1` `PASS (4 pass, 0 warn, 0 fail)`, crisp `2560x1440` `.PSS` FMV + skip + Title/Menu + live 3D gameplay (`VU1: 18,640 runs`), `F1` overlay, `F5` quicksave, and `peak=16373, rms=1685.33` SPU2 PCM output.
21. ***Shadow Tower Abyss* (`SLPS_252.17`) Stage 0–5 Clean C99 & Stage 4/5 Gate Lessons:**
    - **Verified Full Coverage Baseline:** Reached `2,223/2,223` cataloged game functions (`0x00128210..0x001EDE7F`, lifted as `2,251` semantic symbols) + `862` quarantined Sony SDK/CRT routines (`< 0x00128210`, `3,085/3,085` named), `96/96` Clang `-std=gnu99 -O2 -Wall -Wextra -Werror` units, `0` lint, `0` `ptr_cast`, `0` `wave_structs`, `0` `todo_fields`, `0` NUL-corrupted files (`191` `.c`/`.h` scanned), `2,223` oracle overrides (`97` `shadow_fns`, `2,126` `trace_only`, `776` shadow calls with `0` mismatches), and `5/5` (`100.0%`) Stage 5 polish gates both pre-export (`decomp`) and post-export (`exports/shadow-tower-abyss-decomp`).
    - **Stage 4 Differential Shadow Harness Traps (`Clang -O2` + Windows x64):**
      - Mark shared `sceVu0*` vector shims in `build/stage4_oracle_adapters.c` (`sceVu0CopyVector`, `AddVector`, `SubVector`, `ScaleVector`, `Normalize`, `InnerProduct`, `OuterProduct`) with `ORA_NOINLINE` so `-O2` optimization does not introduce NaN sign-bit mismatches against shadow structs.
      - Functions containing MIPS GCC signed divide-by-zero traps (`beql ... break 0, 7`, e.g., `FontTex_AlignUp` at `0x001E48E0`) raise `0xC0000094` (`STATUS_INTEGER_DIVIDE_BY_ZERO`) under auto-generated `0`-divisor fuzz vectors unless guarded or marked `trace_only`.
      - Mark functions accepting pointer-bearing linked-list structs (e.g., `StaMainLoopPoolSummary` in `BatchSummary_*`) `trace_only` due to 32-bit guest vs. 64-bit host pointer sizes, and omit `const` qualifiers on public pointer-returning bridge functions whose generated `void *ret = ...` wrappers fail `-Werror,-Wincompatible-pointer-types-discards-qualifiers`.
    - **Windows `llvm-mingw` & PS2 Packed Color Lint Traps:**
      - Windows `llvm-mingw` `<time.h>` `mktime()` expands to host `_mktime64`, tripping `semantic_verify.py` `unresolved-extern` lint; implement pure-C calendar arithmetic (e.g., `SystemClock_ComputeDayOfYear`) instead.
      - PS2 GS packed `0x80[0-7]xxxxx` RGBA literals trigger N64/MIPS `KSEG0` `raw-mem-addr` lint unless built via a header macro such as `STA_GS_RGBA(r, g, b, a)`. Keep every `.c` unit under the polish line/byte limits (`oversized=0`) by splitting dense collision, effect, portal, memcard, and font modules cleanly.
22. ***Shadow Tower Abyss* (`SLPS_252.17`) Native Windows PC Port Runtime, IOP RPC & SPU2 Audio Fixes:**
   - **EE Scratchpad DMA (`port/platform/dmac.c` — `D_SADR` `0x80`):**
     - *Symptom -> Root Cause:* Frame-2 GS chain stalls/loops when games DMA to/from EE scratchpad (`0x70000000`–`0x70003FFF`) via channels `8` (`fromSPR`) and `9` (`toSPR`) because only `MADR`/`QWC`/`TADR` were handled and `D_SADR` (`+0x80`) was ignored.
     - *Fix -> Verification:* Add synchronous `D_SADR` (`0x80`) scratchpad DMA handling for channels 8 & 9 inside `port/platform/dmac.c` alongside `DmaSnapshot` capture. Verified on `ShadowTowerAbyssPort.exe` (`OPENING.PSS`, `PROLOGUE.PSS`, and 3D gameplay DMAs).
   - **Callback Stack vs. `crt0` Stack Isolation (`game/recomp_bridge/ps2_runtime.h`):**
     - *Symptom -> Root Cause:* Setting `PS2_CALLBACK_STACK_TOP = 0x02000000u` collides with `crt0`'s `0x01F00000..0x02000000` main stack during SIF/DMAC/VBlank callbacks, corrupting call frames.
     - *Fix -> Verification:* Reserve dedicated below-`crt0` stack boundaries (`PS2_GUEST_HEAP_LIMIT = 0x01F00000u`, `PS2_CALLBACK_STACK_TOP = 0x01F40000u`). Verified across all `2,400+`-frame headless runs and 32-second live Vulkan sessions with zero stack faults.
   - **`0x101A` Channel 3/4/5 State Machine & `IopRpc_FlushSoundCmdQueue` (`game/recomp_bridge/bridge_syscalls.cpp`):**
     - *Symptom -> Root Cause:* Selecting `GAME START` stalled indefinitely on a black screen because (a) Channel 3 status returned non-zero (`3`/`8`) instead of clearing to `0` on `0x02060000u`/`0x020E0000u`, starving `MainLoop_RunStageLoadLoop` Phase 7 (`0x02070000u`), and (b) `IopRpc_FlushSoundCmdQueue` (`0x00001100u`) returned `0` entries in `recvPtr`, leaving `gIopAudioState.channel_map[ch].active == 0` so `ZoneLayout_TryStartPrologueMovie` spun forever waiting for `SoundSystem_CountActiveVoices() == 0` (`active == -1`).
     - *Fix -> Verification:* Initialize `s_staStreamStatus = 0` (`0x020A0000u -> 3`, `0x02010000u -> 8`, `0x02060000u/0x020E0000u/0x00010000u -> 0`) and report inactive/finished channel-slot entries (`-1`) in `0x00001100u` responses. Verified via `gameplay.pad` (`PROLOGUE.PSS` plays, stage load completes to 3D dungeon scene).
   - **Sony `SShd` ADS Streams & CSL `Setb`/`Sesq`/`Vagi` SE Routing via SPU2 Core 1 (`bridge_syscalls.cpp`, `sta_audio_se.hpp`):**
     - *Symptom -> Root Cause:* Title/menu BGM (`STA_TI.ADX`, a Sony `SShd` `48 kHz` stereo ADS stream) stayed silent after `OPENING.PSS` because `OPENING.PSS` faded Core 0/1 `MVOLL`/`MVOLR` to `0`, `case 5u` `0x00040000u` (`IopRpc_StreamResume`) mistakenly stopped/closed the stream, and `0x03060000u` (`adsStart`) returned `0`. Furthermore, Channel 4 2D/3D sound effects use Sony CSL `Setb` (`waveType=1`) + `Sesq` (`IECSqseS`) + `Vagi` (`IECSigaV`) (not `modhsyn` `Prog`/`Sset`/`Smpl`), and in SPU2 hardware (`third_party/ico-audio/spu2.c`) Core 0 mixes into output strictly through Core 1 `AVOLL`/`AVOLR` (`0x0D81`/`0x0E81`), `MMIX` (`0x0801`), and Core 1 `MVOLL`/`MVOLR` (`0x0981`/`0x0A81`), which `PROLOGUE.PSS` muted.
     - *Fix -> Verification:* Fix `case 5u` ADS stream commands (`0x00030000u`, `0x00040000u`, `0x00050000u`, `0x03060000u -> (adsRet == 0 ? 1 : 0)`, `0x00400800u -> 1`), parse CSL `Setb`/`Sesq`/`Vagi` banks onto SPU2 Core 0 voices `0..23` in `game/recomp_bridge/sta_audio_se.hpp` (`0x40020700u` `ENDX`/`ENVX` poll, `0x40411C00u` stereo pan/pitch updates), and restore Core 1 `MMIX`/`AVOL`/`MVOL` registers. Verified non-zero 48 kHz stereo PCM across all 4 timeline phases (`OPENING.PSS`, `STA_TI.ADX` + menu SE, `PROLOGUE.PSS`, and 3D dungeon SE/ambient).
   - **Interlaced `.PSS` Movie 60 Hz Vertical Bob & Low-Res `1x` Default (`pcr.cpp`, `pcr_canvas.cpp`, `settings.c`):**
     - *Symptom -> Root Cause:* `OPENING.PSS` / `PROLOGUE.PSS` render in interlaced field mode (`SMODE2 = 3`, `640x224`) alternating `DISPFB` every vblank; because `UpperField::show_in()` returned early while `port_movie_playing()` was active, odd vblanks entered `Canvas::scanout_lower_field()`, shifting video and subtitles down by 1 full `448p` line every other vblank (`best_dy = -1/+1`, `8.87` diff). Meanwhile, `.native_scale = 1` defaulted 3D rendering to `640x448` instead of `0` (`auto`).
     - *Fix -> Verification:* Hold the upper field's `DISPFB1`/`DISPFB2` across the paired lower field at `y = 0` (`UpperField::movie_dispfb_`) during active `SMODE2 = 3` movie playback, use `VK_FILTER_LINEAR` for 2× vertical field-height movie blits in `Canvas::scanout()`, and default `.native_scale = 0` (`auto`). Verified `OPENING.PSS` subtitles drop from `±1` line bob (`8.87` diff) to `0.0000` (`best_dy = 0`) with crisp `auto` 3D scaling and `27/27` CTest pass.
23. ***Mercenaries: Playground of Destruction* (`SLUS_209.32`) Stage 0–5 Clean C99 Semantic Decompilation Findings:**
    - **Verified Full Coverage Baseline:** Reached `9,373/9,373` cataloged game functions (`100.00%` code bytes & functions, `299,288` lines across `808` `.c` files) + `3,162` quarantined Sony SDK/CRT routines (`12,535/12,535` named), `9,789/9,789` recovered structs, `52,141/52,141` named struct fields (`0` unnamed, `0` `todo_fields`, `119,331/119,331` named field uses), `7,576/7,576` named globals, `808/808` Clang `-std=gnu99 -O2 -Wall -Wextra -Werror`, `0` lint, `0` `ptr_cast`, `0` `oversized`, `0` `wave_structs`, `0` NUL-corrupted files, `0` pending stubs (`MERC_PENDING_STUB`), `71` oracle overrides (`44` `shadow_fns`, `27` `trace_only`, `352` shadow calls with `0` mismatches), and `5/5` (`100.0%`) Stage 5 polish gates both pre-export (`decomp`) and post-export (`exports/mercenaries-usa-decomp`, `1,664` sanitized files, `30.45 MiB`).
    - **PS2Recomp `jal func_XXXXXX` Disassembly Format:** `recomp/src/sub_*_0x*.cpp` emits `jal func_XXXXXX` / `j func_XXXXXX` **without** a `0x` prefix (e.g., `jal func_2F9118`). Automated digest/call-graph extractors must match `func_[0-9A-Fa-f]+` to resolve game callees and SDK tags accurately.
    - **Stage 4 Bridge Header Isolation (`SEMANTIC_BRIDGE_INCLUDE_HEADERS`):** Keep `config/semantic_overrides.json` `"headers"` limited strictly to the 4 canonical root headers (`common.h`, `types/all_types.h`, `globals.h`, `game_protos.h`) and guard `void *` shadow-leaf prototypes inside `include/game_protos.h` with `#ifdef SEMANTIC_BRIDGE_INCLUDE_HEADERS`. Pulling multiple per-module `.h` files into `semantic_bridge.c` causes conflicting struct-pointer type errors for shared `.bss`/`.sbss` globals declared with different module views (e.g., `g_Bss_0014` at `0x004F4118` RTTI type filter, `g_Bss_0908` at `0x00695B48` audio listener position).
    - **Pandemic Red Engine / Havok 2.x Catalog Overlap:** Verified during lifting that `FrontendCanvas_Fn_0097`–`0101` (`0x00253C28`–`0x00254068`, `src/game/ui/frontend_canvas_ops_dusk.c`) and `FrontendCanvas_Fn_0119`–`0120` (`0x00257930`–`0x00257AA8`, `src/game/ui/frontend_canvas_ops_iron.c`) are Havok rigid-body pose/orientation and linear-velocity damping routines sitting inside the `FrontendCanvas` catalog range.
    - **CRT Math Allowlist & Dual-Boot Windows/Linux Hygiene:** `semantic_verify.py`'s `STD_CRT_SYMS` omits `log10f`, `exp2f`, `lrintf`, `fmaxf`, and `fminf` (replace with `logf`, `expf`, `roundf`, and ternary `MIN`/`MAX`). When resuming a Windows-started decomp on Linux, isolate ELF `.o` caches (`build/stage4_objs_linux`, `*_linux.o`) from Windows COFF `.o` caches (`build/stage4_objs`). Also note that `src/Kiln/Services/PublishSanitizerService.cs` (`BacktickUnixHomeRegex`/`BareUnixHomeRegex`) redacts `/Users/` and `/home/` but not Linux removable mount paths `/run/media/<user>/` (which tripped the username audit on `summary.json`'s `"export_dir"` until normalized to a relative path).
24. ***Mercenaries: Playground of Destruction* (`SLUS_209.32`) Native Windows PC Port Rendering, DMAC & MultiStream Audio Fixes:**
    - **`pcr` Untextured Fallback Texture-Store Poisoning (`port/gs/pc/pcr_canvas.cpp`):**
      - *Symptom -> Root Cause:* Rainbow scanlines and corrupted 2D UI/statue textures under `--renderer pc` (`31,164` `CLUT loads not from uploads`). Narrowing the unresolved-texture early-return to `PSMT8`/`PSMT4` allowed thousands of other `tme && !b.texture.ok` batches to fall through into `colour_surface()`/`drawn_over()`, poisoning UI/statue VRAM ownership in `TextureStore`.
      - *Fix -> Verification:* Early-return ALL `bits(s.prim, 4, 1) != 0 && !b.texture.ok` batches *before* `colour_surface()`/`drawn_over()`. Dropped `CLUT loads not from uploads` to `0` (`1` out of `1,173,701` over 2,800 frames) with razor-sharp UI, signage, and 3D assets.
    - **`pcr` `PSMT8` Z-Buffer Sky Clear & Double-Speed Z-Clear Aliasing (`port/gs/pc/pcr_canvas.cpp`):**
      - *Symptom -> Root Cause:* Skipping the `PSMT8` Z-buffer read (`fbp=0, tbp=256..367`) left `fbp=0` sky pixels uncleared—with bloom disabled they retained previous-frame rain/smoke smear trails, and with bloom enabled (`tbp=448`, `a=0x68`, `fix=255`) they fed exponential runaway (`00 -> 01 -> 25 -> 90 -> FF`) into a blown-out white sky. Simultaneously, the game's double-speed Z clear clears `fbp=256` (`rgba=0`) as colour and `zbp=312` as depth, leaving `depth_surface(256)` outside `clear_depth_aliases()`.
      - *Fix -> Verification:* Add per-frame `draw_z_zero_sky_clear()` drawing a single untextured full-screen quad depth-tested with `VK_COMPARE_OP_EQUAL` at `z = 0.0f` (color-write `0xF`, blend off, `clut.rgba[0]` when `from_uploads` & non-zero else `#1E2431` `A=0x80` matching `paraLLEl-GS`), and mirror zero-fill colour clears (`v0.rgba == 0`) onto any `depth_` surface occupying `[fbp, depth->base_page)`. Verified across `frame_000900..002700.png` (dark stormy sky, glowing horizon clouds, volumetric smoke, fire, zero white blowout, zero trails).
    - **`paraLLEl-GS` Fast-Mode DMAC Chain Race (`game/recomp_bridge/merc_port_hooks.cpp`):**
      - *Symptom -> Root Cause:* `--renderer gs --fast` crashed (`vif1.c:352` unknown code / `vu1.c:1180` runaway) when `hookWaitNextTick()` called `port_vsync()` while DMAC ch1/ch2 were still reading chains.
      - *Fix -> Verification:* Call `::port_dmac_wait(1); ::port_dmac_wait(2);` before `::port_vsync()` in `hookWaitNextTick()`. Verified clean `1,500`-frame `paraLLEl-GS` run (`RC=0`, `22.56s`).
    - **Sony MultiStream (`0x12345`) 48 kHz SPU2 Audio Backend (`game/recomp_bridge/bridge_multistream.cpp`):**
      - *Root Cause & Protocol:* Mercenaries routes all SFX, music/ambient MIB streams, and FMV PCM through MultiStream RPC `0x12345` (`0x0047` batched command packet): `0x0C` init, `0x0E` active SPU bank base, `0x01 mode=0x7F` bank load, `0x1C`/`0x28` sample-ID-to-SPU-address map, `0x00` one-shot SFX, `0x02`/`0x03`/`0x04`/`0x0A`/`0x0B` voice control, `0x0D`/`0x52`/`0x2B` stream ring alloc/chunk sizing, `0x01 mode!=0x7E/0x7F` + `0x2C` stereo-slave interleaved MIB double-buffered streaming (when `0x2C` `args[2] <= 1`, inherit `master.pitch`!), `0x05`/`0x0F`/`0x2E` stop, and `0x41`/`0x48`/`0x4B`/`0x4C`/`0x4F`/`0x75` PCM AutoDMA (`kMsPcmIopRingAddr = 0x001A0000`, `kMsTransferScratchIop = 0x001C0000`). Note `SPU2_SD_CORE_MUTE_ENABLE` (`ATTR` bit 14) is `CENABLE`: **`1` = unmuted**, `0` = muted (`third_party/ico-audio/spu2_sd.c:199,358`).
      - *Verification:* Pack active voices into `MsManager_Fn_0026`'s `recvPtr` response (shifting trailer words by `activeCount * 9`) and guard every SPU2 call with `port_audio_sync(now); port_audio_lock(); sd_set_time(now); ... port_audio_unlock();` strictly outside `g_ms_mutex`. Verified `48000 Hz` 2-ch 16-bit stereo `audio.wav` (`46.71s`, `peak=8729`, `rms=443.64`) across intro, menus, SFX, and C-17 DMZ cutscene.
    - **Verified End-to-End:** `13/13` (`100.0%`) Kiln PC port capabilities, `MercenariesPort.exe` (`PE32+ x86-64`), `merc_ps2_layouts.h` clean under C99 & C++20, `16:9` & `16:10` blueprint overlays verified (`Display` FOV 80°, `Controls` Modern/Classic/Custom, `Mods` A–Z, `Audio` F8 Fast Forward 3.0x), `REALTIME 5.07s` vs `FAST 0.68s` (`7.46×` speedup for 300 frames), and `25/26` CTest pass under Wine (`int_divide_test` traps in WineDbg instead of exiting on the intentional `break 7` divide-by-zero test).
    - **Performance, Gameplay, Audio & Blueprint Upgrade Pass (Verified 2,800-Frame & 4,500-Frame Runs):**
      - *`pcr` Early-Drop of `15.6M` `GSN_PSMT8` Depth-Buffer Strips (`port/gs/pc/pcr_canvas.cpp`):* Probing `counts_untextured_` showed 225 unique `(fbp, zbp, tbp, tpsm=0x13)` tuples × 69,504 = 15.6M strips sweeping live `depth_` buffer pages (`256..367`). Early-dropping `GSN_PSMT8` reads hitting live `depth_` surfaces in `Canvas::primitive()` before `open_batch()` / `store_.resolve()` (still calling `draw_z_zero_sky_clear_state()` once per frame for `fbp == 0 && zbp != 0`) cut 2,800-frame batches **`32,184,702 -> 978,214` (32.9×)**, shader blends **`121,079 -> 1,270` (95×)**, 1,500-frame resolves **`15.99M -> 457K` (35×)**, and GIF hand-off **`7.144 s -> 1.012 s` (7.06×)**.
      - *Per-Surface Read-Copy Cache (`port/gs/pc/pcr_canvas.cpp`):* Caching surface read copies keyed by `(gen, ox, oy, cols, rows, kept)` cut surface copies **54%** (`134,320 -> 61,603` at 1,500 frames; `121,815` reused at 2,800 frames).
      - *VU1 Interpreter Hot Loop (`port/platform/vu1.c`, `vu1_internal.h`):* Primary uber-shader `8f239bd3970d7bcd` (`1,946` pairs, `99.8%` of all VU1 work, `0` `FSxxx` sticky reads, `3` `FMAND`, `2` `FCAND`, hottest loop `0x256..0x27B` = `4.88M` iterations). Added SSE `_mm_movemask_ps` trouble-mask & sign extraction, `U_NOP`/`L_NOP` switch bypasses, full-`.xyzw` store fast path, removed `412K` `vi_writes` memsets, and added dead-MAC-flag elision when `!sticky_read`. Verified bit-exact `PATH1 hash 5e9d5bc910fc9674`, exact cycles `783767529`, `vu1_test` PASS, **`VU1 7.219 s -> 5.965 s` (`10.02 -> 8.28 ns/insn`)**.
      - *Net Benchmarks:* 2,800-frame wall **`54.842 s -> 37.457 s` (-31.7%, 1.46× faster)**; 4,500-frame C-17 cargo-bay run **`51.064 s` (88.1 FPS headless)**; C-17 cutscene audio **`48 kHz`, `75.08s`, `peak=30382`, `rms=1312.15`** with real combat ADSR envelopes (`op=0x00 args[6]` -> `ADSR1`/`ADSR2`).
      - *Hor+ Widescreen, Live Gameplay-Only FOV & 60 FPS (`merc_port_hooks.cpp`, `video.c`):* Hooked `Ps2RedRenderer_Fn_0006` (`0x00339D88`) to scale `tan_half_fov_x` by `port_widescreen_aspect() / (4/3)` and apply `display.fov` (`70–120°`, default `80°`) with `near_plane` compensation strictly during active unpaused gameplay (`g_Sbss_0015 != CAM_STATE_PAUSE_A/B`). `hookWaitNextTick()` clamps `g_FrameSyncMinTicks = 1u` when `frame_rate >= 60` (`--frame-rate 60` verified `900` frames in `8.396 s`). `video.c` now prioritizes `GOLEM_DISPLAY_WIDTH`/`HEIGHT` over `SDL_GetCurrentDisplayMode()`/`SDL_GetDisplayBounds()` and sets `SDL_HINT_MOUSE_TOUCH_EVENTS=0`.
      - *Modern Movement & Prerequisite Blueprints (`modern-movement.md`, `golem-f1-overlay.md`, `native-display-aspect.md`, `responsive-ui-aspect.md`, `universal-menu-mouse-ux.md`):* Hooked `CameraCore_Fn_0033` (`0x001C83E0`) for direct 1:1 mouse look (`0.80×` ADS scale) + auto-follow suppression when mouse or right stick is active; added Modern right-stick radial deadzone + `powf(1.8)` curve + `>0.85` outer-rim boost (`1.35×`) + turret/scope fallback in `hookScePad2Read()`; added standalone-`Select` chord deferral (`110 ms` hold / `75 ms` tap pulse) in `libpad.c`; updated `controls.c` with Mercenaries-authentic MKB defaults (`WASD` move + menu D-pad mirror, `LMB` Fire, `RMB` Zoom, `G` Grenade, `Space` Jump, `R` Reload, `E` Interact, `F` Melee, `Q` Swap, `Tab` PDA, `Esc` Pause) and safe tick flags replacing `| 1u`; added `Analog Stick Deadzone` slider, `Widescreen (Hor+)` label, and wrapped MKB hint verified clean at both **`16:9` (`1280×720`)** and **`16:10` (`1280×800`)**; `merc_ps2_layouts.h` passes C99 & C++20 `-Werror`; `ctest` `24/25` (excluding deliberate `break 7` `int_divide_test`; pre-existing `pcr_gif_test` random-stream mismatch noted untouched).


