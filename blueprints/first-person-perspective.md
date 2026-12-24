---
id: first-person-perspective
title: First-Person Perspective
category: Camera & View
platforms: all
genre: Gameplay
donor_game: Jet Force Gemini / Castlevania - Legacy of Darkness
donor_port_rel: pc port/Jet Force Gemini (U) [!]
summary: Living cross-system blueprint for an opt-in First-Person Perspective toggle in Golem F1 Settings with a "hand shows weapon" view — hiding the player's body minus arms, hands, and held weapons — across N64, PS1, PS2, and PC ports.
tags: all, n64, ps1, ps2, pc, gameplay, camera, first-person, perspective, viewmodel, hand-shows-weapon, body-culling, near-clip, immersion
---

# First-Person Perspective

Opt-in **First-Person Perspective** toggle for 3rd-person games across all platforms (`N64`, `PS1`, `PS2`, `PC`), designed to pair seamlessly with **Modern Movement** (`WASD` + 1:1 mouse look / twin-stick camera). Instead of merely floating a disembodied camera in front of the player, this blueprint aims for a **"hand shows weapon"** feel: hiding the player's head, torso, legs, cape, and backpack while keeping **arms, hands, and held weapons** visible in the foreground.

> **Living Blueprint:** Every engine handles skeletons, draw lists, and weapon attachments differently (e.g., separate attached weapon sub-models vs. baked hand meshes vs. single-mesh skinned characters). This document records what we set out to achieve and the first two proven implementations (**Jet Force Gemini** and **Castlevania: Legacy of Darkness**). Expect to refine offsets, viewmodel tuning, animation poses, and platform-specific techniques as more games adopt it.

---

## Blueprint Checklist

- **Golem F1 Settings Toggle (`Display -> Screen & View`):** Opt-in `First-Person Perspective` toggle (`d.has_first_person = true`, default `false`) persisted under `display.first_person` in `userdata/settings.json` and reset to `false` on Display defaults reset.
- **Eye-Anchored Camera & Facing Sync:** Places the camera at each character's verified eye height (with smooth crouch/swim/form interpolation), widens pitch range to ~`±70°` (`[-1.22, +1.22]` rad), runs a short wall-clearance raycast so the eye never clips through walls, and keeps player facing aligned with camera forward when not locked onto a target.
- **Tighter Near-Clip Plane & Cache Invalidation:** Lowers the projection matrix `near` clip plane while FP is active (`~0.65`–`2.5` units depending on engine world scale) so foreground hands and weapons never slice open, and invalidates any game-side FOV/projection cache whenever FP toggles on or off.
- **"Hand Shows Weapon" Selective Body Culling:** Hides head, torso, legs, capes, skirts, and backpacks while keeping arms, hands, and held weapons opaque and visible — using the engine's cleanest zero-artifact mechanism (never deleting matrices that child weapons or hitboxes depend on).
- **Automatic 3rd-Person Fallback:** Cleanly restores 3rd-person camera AND full body visibility during cutscenes, fixed/lobby cameras, death, ledge hangs/scripted grabs, pause menus, overlays, special/vehicle states, and zoomed sniper scopes.

---

## 1. Shared Golem F1 Settings Toggle & Persistence

All ports use the shared toggle inside `toolchain/bundled/golem-overlay/`:

1. **`GolemDisplayState` (`golem_overlay_model.h`):**
   - `bool has_first_person = false;` (opt-in per port)
   - `bool first_person = false;` (live toggle state)
2. **UI Placement (`golem_overlay_pages.cpp`, `Display -> Screen & View`):**
   - Rendered directly beneath **Field of View** inside `CardScreen`:
     - Label: `First-Person Perspective`
     - Signals `GOLEM_ACT_SETTINGS_CHANGED | GOLEM_ACT_VIDEO_CHANGED` immediately on toggle.
   - Resets `d.first_person = false;` inside **Reset Display & Video to Defaults**.
3. **Port Persistence (`port/include/port/settings.h`, `port/overlay/settings.c`):**
   - Store `bool first_person;` inside the video settings struct (default `false`).
   - Read/write JSON key `display.first_person` in `userdata/settings.json`.
   - Sync both directions in `port/overlay/overlay.cpp` (`sync_state_from_port` / `sync_state_back_to_port`).
   - Push changes live in `port/main.cpp` on startup and inside `rflags & 1u` / `rflags & 2u`.

---

## 2. Eye-Anchored Camera, Pitch Range & Wall Clearance

1. **Per-Character Eye Heights:**
   - Read character ID / form dynamically from engine state and maintain a smoothed `eye_y` offset above root position (handling crouch, swim, jetpack, or monster/alt forms cleanly).
   - Snap `eye_y` immediately on teleports / scene loads (`fabs(target - cur) > 40..45` units).
2. **Avoid Raw Head-Bone Jitter:**
   - Anchoring directly to an animated head bone produces nausea during jumps, flips, and attacks. Anchor to `(root.x, smoothed_eye_y, root.z)` plus a small forward offset (`~1.6`–`3.0` world units) to clear shoulders/neck.
3. **Short Wall-Clearance Cast:**
   - Cast from `(root.x, eye_y, root.z)` to `(eye_x, eye_y, eye_z)` using the game's native camera collision helper (`level_helper_5` in JFG, `cam_raycast_closest_solid` in CVLoD) so looking into walls never pokes the near plane through geometry.
4. **Expanded Vertical Pitch & Facing Sync:**
   - Widen FP pitch clamp to roughly `[-1.22f, +1.22f]` rad (`±70°`), and recenter to `0.0f` (level horizon) rather than a downward 3rd-person shoulder angle.
   - Sync actor facing yaw to camera forward during free-roam/attacking (yielding to lock-on) so attached arms and weapons always point ahead of the viewer.
5. **Pair with Modern Movement:**
   - Follow the exact handedness and angle signs verified in [`modern-movement.md`](modern-movement.md) so mouse look and twin-stick right stick behave identically in 1st- and 3rd-person.

---

## 3. Near-Clip Plane & Projection Cache Invalidation

Most 3rd-person console games set `near` between `3.0f` and `10.0f` (sometimes up to `30.0f`). In first-person, foreground hands and weapons routinely sit `1.5`–`12` units from the camera and will clip without adjustment.

1. **Clamp `near` Inside the Perspective Hook:**
   - Never early-return on default FOV before running the FP near-clip check!
   - On N64 `guPerspectiveF(mf, perspNorm, fovy, aspect, near, far, scale)`, `near` sits at `MEM_W(0x10, ctx->r29)` (`f32` bits):
     - **Castlevania: Legacy of Darkness** (smaller world scale, native `near = 3.0..9.0f`): clamp `near <= 0.65f`.
     - **Jet Force Gemini** (larger world scale, native `near = 10.0f`): clamp `near <= 2.5f`.
2. **Invalidate Cached Projection State on Toggle:**
   - If the game caches its last FOV float to skip calling `guPerspectiveF` (e.g., JFG's `gEngineStateVar_224` at `0x800FB078`), zero/invalidate that cache whenever FP toggles or transitions between FP and 3P fallback so the matrix updates immediately on the next frame.
3. **Prevent Translucent Fade-Outs:**
   - Many 3rd-person games fade the player translucent when the camera gets close or during aiming/swimming (e.g., JFG's `objects_helper_42`). Force the player **opaque (`0xFF`)** in FP mode — **except** keep native `0` alpha during full-screen sniper scopes so the weapon model doesn't block the scope overlay.

---

## 4. "Hand Shows Weapon" — Proven Engine Patterns

Never zero parent bone matrices (e.g., `pelvis`/`torso`) to hide the body: that breaks child attachment matrices, stretches shoulder-bridged triangles across the screen, and can kill shadows, hitboxes, or projectile muzzle points. Pick the pattern that matches the target game's renderer:

### Pattern A: Scene-Graph Node Skip + Pre-Matrix Arm Pose (`Castlevania: Legacy of Darkness`)
Best when each limb (head, torso, legs, upper arm, forearm, hand, cape) is a separate scene-graph node whose children load independent world matrices.

- **Body Culling (`func_80007018` draw-node hook):**
  - Cache the player's non-arm descendant nodes (everything under `pelvis` **excluding** `l_upper_arm` and `r_upper_arm` subtrees, and **never** skipping the root `player_fig` node since it sets the character's palette/texture segment base!).
  - Return early from the single-node draw function when `ctx->r4` is in the hidden set.
  - Because external weapons (whip, short sword, revolver, magic orbs, subweapons) are separate scene nodes attached via `attach_node` to `r_hand`/`l_hand`, they remain **100% visible** and tracked automatically — and baked hand items (Carrie's magic rings, Cornell's human/Man-Beast claws) stay visible automatically too!
  - Zero RDRAM flags are mutated, so toggling FP off, entering a cutscene, or loading a savestate restores the full body cleanly.
- **Foreground Ready Pose (`func_8000C914` pre-matrix hook):**
  - Vanilla idle/run animations hang arms at the player's sides below the FP frustum.
  - Smoothly blend an idempotent ready-guard rotation onto `l_upper_arm`/`l_forearm`/`l_hand` and `r_upper_arm`/`r_forearm`/`r_hand`, dynamically tracking camera pitch (`pitch_s16 / 2`) so hands stay framed in the lower foreground.
  - Yield smoothly to native animation during attacks (`action_state == 9`), blocks, and hitstun so swings whip cleanly across the viewport.

### Pattern B: GBI Per-Bone Triangle Mask + Camera-Space Weapon Viewmodel (`Jet Force Gemini`)
Best for skinned / multi-bone-per-batch meshes (where shoulder triangles bridge torso and upper-arm bones!) paired with a separate hand+weapon sub-model.

- **Thread-Safe Per-Bone Triangle Filter (`rt64_gbi_f3djfg.cpp` + `objPrintModelObject`):**
  - Embed a custom `G_NOOP` command (`w0 = 0x004A4647` `'JFG'`, `w1 = boneMask`) directly into the display list before drawing the player body, and reset `w1 = 0xFFFFFFFF` right after. Embedding in the DL guarantees 100% thread safety with RT64's async graphics thread.
  - Track each matrix slot's bone index (`(segAddr & 0x00FFFFFF) >> 6` when `dmaOffsetMtx != 0`), mark each vertex hidden when its active bone is masked out, and **skip any triangle where any of its 3 vertices is hidden** — completely eliminating stretched shoulder-bridge triangles!
  - During R-aim, mask keeps arms+hands visible (`0x000003F0` for Juno & Vela; `0x00018000` / `0x000000C0` for Lupus base/hover).
  - During free-roam, mask emits `0x00000000` so detached hip-level arms don't float awkwardly under the camera while the viewmodel takes over.
- **Camera-Space "Hand Shows Weapon" Viewmodel (`objects_helper_16` pre/post hooks):**
  - In JFG, the character's **right hand gripping the equipped weapon** is already baked into the separate `gun_obj->parts[weapon_id]` sub-model drawn using `ctrl->gun_mtx` (`ctrl + 0x78`).
  - Save the 16 floats of `ctrl->gun_mtx` right before `objects_helper_16`, substitute a camera-locked viewmodel matrix positioned in the lower-right foreground (`cam_pos + right*R - up*D + fwd*F`) with subtle figure-8 walk bob and recoil kickback (`ctrl + 0x1F6`), and **restore the original `ctrl->gun_mtx` immediately after** so bullet spawns, muzzle flashes, and collision remain 100% untouched!

### Future Platforms (`PS1` / `PS2` / `PC` Notes)
- **PS1 (Psy-Q / PsyCross / PGXP):** Prefer Pattern A (skipping TMD/RSD limb packet submission by bone/part index while leaving hand/weapon packets intact), and tighten `SetGeomScreen` / near-Z clip checks carefully for PS1 fixed-point precision.
- **PS2 (EE / VU1 / GS):** Either skip per-part VIF/DMA draw packets (Pattern A) or inject a camera-space viewmodel matrix into the weapon draw packet before GS submission (Pattern B).
- **Native PC:** Same two choices map directly to mesh/submesh visibility masks (body parts vs. arms/weapon) or a dedicated viewmodel pass with a cleared/scaled depth range.

---

## 5. Automatic 3rd-Person Fallback Matrix

Always clear `fp_active = false` at the top of each camera tick before eligibility checks so **every** early-return automatically restores the 3rd-person camera and full player body:

| State / Event | Behavior |
| :--- | :--- |
| Cutscenes / `animseqCamera` / `cutscene_freeze` | Auto-fallback to 3P, full body visible |
| Fixed / Lobby / Static camera volumes | Auto-fallback to 3P, full body visible |
| Death / Respawn / Stage init | Auto-fallback to 3P, full body visible |
| Ledge hang / scripted grabs / vehicle or special slots (e.g., Floyd) | Auto-fallback to 3P, full body visible |
| Pause menu / F1 overlay / frontend menus | Auto-fallback (or freeze cleanly), cursor released |
| Sniper zoomed scope (`weapon == 7 && zoom > 1.35`) | Keep FP camera, allow native alpha hide so gun clears scope |
| Toggling FP off in F1 Settings | Immediate return to 3P, FOV cache invalidated, full body restored |

---

## 6. Reference Implementations & Verification Checklist

- **Shared Overlay Toggle:** `toolchain/bundled/golem-overlay/include/golem_overlay/golem_overlay_model.h`, `src/golem_overlay_pages.cpp`
- **Jet Force Gemini (Pattern B):**
  - `pc port/Jet Force Gemini (U) [!]/port/jfg_modern_camera.cpp`
  - `pc port/Jet Force Gemini (U) [!]/port/rt64_gbi_f3djfg.cpp`
  - `pc port/Jet Force Gemini (U) [!]/port/jfg_libultra_shims.cpp`
  - `pc port/Jet Force Gemini (U) [!]/recomp/generate_port_recomp.py`
- **Castlevania: Legacy of Darkness (Pattern A):**
  - `pc port/Castlevania - Legacy of Darkness (U) [!]/port/cvl_twin_stick_camera.cpp`
  - `pc port/Castlevania - Legacy of Darkness (U) [!]/port/cvl_libultra_shims.cpp`
  - `pc port/Castlevania - Legacy of Darkness (U) [!]/recomp/generated/funcs_2.c` (`func_80007018`)

### Port Verification Checklist
- [ ] `display.first_person` defaults to `false` and round-trips `true` -> `false` in unit tests (`settings.c`).
- [ ] Toggling **First-Person Perspective** in `F1 -> Display -> Screen & View` updates live without restart.
- [ ] Head/torso/legs/capes/backpacks are hidden; arms/hands/weapons stay opaque and unclipped while looking up, down, and strafing.
- [ ] Attacking, aiming, jumping, crouching, swimming, and changing characters/forms all behave cleanly.
- [ ] Cutscenes, deaths, menus, and F1 overlay cleanly restore full body and 3rd-person behavior.
- [ ] Zero crash/hang in 6-second Vulkan smoke test.
