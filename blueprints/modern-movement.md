---
id: modern-movement
title: Modern Movement
category: Controls
platforms: all
genre: Gameplay
donor_game: 007 The World Is Not Enough / Castlevania - Legacy of Darkness / Eternal Ring
donor_port_rel: pc port/007 The World Is Not Enough
summary: Unified modern controls for 1st-person and 3rd-person games across all platforms — Mouse & Keyboard (decoupled WASD forward/back/strafe + direct 1:1 mouse yaw/pitch) paired with Twin-Stick Controller (Left Stick forward/back/strafe + Right Stick camera yaw/pitch) under Golem's Smart Control Filter.
tags: all, n64, ps1, ps2, pc, controls, modern-movement, fps, third-person, first-person, twin-stick, wasd, mouse-keyboard, mouse-look, camera, sensitivity, invert-camera, auto-level, auto-follow
---

# Modern Movement

Unified modern control blueprint combining **Mouse & Keyboard (`MKB`)** and **Twin-Stick Controller (`Modern`)** for both **1st-person** and **3rd-person** games across all platforms (`N64`, `PS1`, `PS2`, `PC`) under Golem's **Smart Control Filter**. Whether playing with `WASD` + mouse or dual-analog controller, **Left Stick / `WASD`** handles forward/backward movement and strafing while **Right Stick / Mouse** handles smooth, direct camera yaw and pitch — leaving **`Classic`** (1:1 untouched original console controls) one toggle away in `F1 -> Controls`, and **`Custom`** available for manual overrides.

> **Core vs. Tracked Mods:** Input profile separation, decoupled `WASD` / Left Stick movement + strafing, calibrated 1:1 mouse look, twin-stick Right Stick camera curves/orbit math, auto-level & auto-follow suppression, `F1 -> Controls` sensitivity/inversion toggles, and gameplay mouse capture belong in the **PC Port Core** (`port/`). Game-specific gameplay or balance tweaks (such as disabling Auto-Aim, full movement while aiming, altered scoped zoom defaults, split `Use`/`Reload` actions, damage scaling, or dodge i-frames) belong inside siloed `mods/<folder>/` directories and Golem's **Mods** workspace per [`agent_docs/PC_PORT_WORKFLOW.md`](../agent_docs/PC_PORT_WORKFLOW.md) (no separate Vanilla build required).

---

## Blueprint Checklist

- **Smart Control Filter (`Modern` / `Classic` / `MKB` / `Custom`):** Auto-engages `Modern` twin-stick on controller and `MKB` on mouse/keyboard while keeping 1:1 `Classic` console controls one toggle away in `F1 -> Controls`.
- **Decoupled Movement (`WASD` & Left Stick):** `W`/`S` or Left Stick Y moves forward/backward and `A`/`D` or Left Stick X strafes left/right relative to the active camera/view without unwanted yaw turning or axis drift.
- **Direct 1:1 Mouse Look (1st & 3rd Person):** Calibrated pixel-accurate mouse yaw & pitch (`kMouseYawRadPerPx`, `kMousePitchRadPerPx`) with zero deadzone or acceleration, independent `mouse_sensitivity`, independent `Invert Camera X` & `Invert Camera Y` toggles, and `80%` precision slowdown while aiming.
- **Twin-Stick Right-Stick Camera (1st & 3rd Person) with Separate Stick Sensitivity & X/Y Inversion:** Right Stick drives camera yaw & pitch just like the mouse — circular radial deadzone (`0.15` default), progressive response curve, optional sustained outer-rim turn boost, ADS/zoom scaling, independent **`Invert Camera X` & `Invert Camera Y`** toggles editable live in the Golem F1 Menu (`F1 -> Controls`) and persisted in `userdata/settings.json`, and an **independent** `stick_sensitivity` / `twin_stick_sensitivity` slider (never shared with `mouse_sensitivity`; scaled ~3x higher by default on slow console speed-cap games so analog turning feels crisp out of the box).
- **Auto-Level & Auto-Follow Suppression:** Disables 1st-person pitch auto-centering (`Look Ahead` / `Look Spring`) and 3rd-person behind-player auto-follow while `MKB` or `Modern` is active, cleanly yielding to lock-on/recenter, fixed cameras, cutscenes, and `Classic` mode.
- **Gameplay Mouse Capture, Menu Release & Menu-Mode Restoration:** Locks relative mouse mode during active gameplay via the 5-layer capture predicate, releases the cursor automatically in menus/overlays, and restores Left Stick -> D-Pad/UI navigation whenever `menu_mode` is active.

---

## 1. Smart Control Filter, Config & Menu-Mode Restoration

1. **Profile Separation (`port/input/controls.c`, `port/include/port/controls.h`):**
   - Resolve active input device + `classic_controls` / `custom_controls` flags to `Modern` (`*_PROFILE_MODERN`, formerly `MODERN_TWIN_STICK`), `Classic` (`*_PROFILE_CLASSIC`), `MKB` (`*_PROFILE_MKB`), or `Custom` (`*_PROFILE_CUSTOM`).
   - Accept legacy `"Modern Twin Stick"`, `"modern_twin_stick"`, `"twinstick"`, `"Retro N64"`, `"Mouse & Keyboard"`, and `"Auto"` strings in `userdata/settings.json` for backwards compatibility.
   - Note: for newly ported games without game-specific `Modern` tweaks yet, `Modern` mirrors `Classic` 1:1 until twin-stick camera/movement hooks are wired.
2. **Persisted Control Config (`userdata/settings.json` -> `"controls"`):**
   - `mouse_sensitivity`: independent `float` slider for mouse look only (`[0.20f, 3.00f]` or `[0.05f, 10.0f]`, never shared with analog stick sensitivity).
   - `stick_sensitivity` (or `twin_stick_sensitivity`): independent `float` slider for right-stick look only. Default `1.00f` when using calibrated rad/s rates, or **`3.00f` (~3x higher)** (`[0.50f, 6.00f]`) when scaling slow native console turn/look caps (`limits.top_turn`, `limits.top_look`).
   - **Rule:** Always expose separate **Mouse Sensitivity** and **Stick Sensitivity** sliders in `F1 -> Controls` (and any in-game Option menu); never combine mouse and controller stick sensitivity into a single control.
   - `invert_look_x`: `bool` (default `false`; also accept PS2 `"invert_x"` alias for backwards compatibility).
   - `invert_look_y`: `bool` (default `false`; also accept PS2 `"invert_y"` alias for backwards compatibility).
   - `stick_deadzone`: `float` (default `0.15f`).
   - `trigger_threshold`: `float` (default `0.25f`).
   - `classic_controls`: `bool` (default `false`).
   - `custom_controls`: `bool` (default `false`).
3. **Menu-Mode Override (`Controls_SetMenuMode(true)`):**
   - Whenever `menu_mode == true`, route Left Stick (`|lx|, |ly| >= stick_deadzone`) to `DPAD_UP/DOWN/LEFT/RIGHT` alongside D-Pad, keep natural Confirm (`A`) / Cancel (`B`) mappings, and suppress gameplay Right Stick camera writes so twin-stick remapping never breaks vanilla menus.
4. **Thread-Safe Snapshot (`PeekModernInput`):**
   - Publish normalized movement, accumulated mouse deltas, and radial-deadzone-filtered `right_stick_x` / `right_stick_y` (`[-1.0f, +1.0f]`) under mutex or atomic spinlock in `controls.c` so the game/recomp thread reads clean input without fighting frame pacing.

---

## 2. Decoupled Movement (`WASD` & Left Stick — Forward/Back + Strafe)

Both `MKB` (`WASD`) and `Modern` (`Left Stick`) share the exact same decoupled movement goal: **forward/backward + left/right strafing** with zero legacy stick-turn contamination.

1. **`MKB` Vector Input (`controls.c`):**
   - Compute normalized `move_x = D - A` (`[-1.0f, +1.0f]`) and `move_y = W - S` (`[-1.0f, +1.0f]`), clamping diagonal magnitude `sqrt(move_x^2 + move_y^2) <= 1.0f`.
   - Keep `OSContPad.stick_x = 0` and `stick_y = 0` during active gameplay under `MKB` so legacy turn/pitch math cannot fight mouse look. (Only populate pad stick navigation in menu mode if menus read analog stick input.)
2. **`Modern` Controller Left Stick (`ApplyRadialDeadzone`):**
   - Apply circular radial deadzone (`dz = 0.15f`, `kOuterCap = 0.96f`) to `(lx, ly)` so diagonal movement stays circular and reaches full `1.0f` throw cleanly without corner clipping or axial snap.
3. **1st-Person Engine Injection (Post-Input Hook):**
   - Verify the target game's world-space sign for forward (`+1.0f`) and strafe (`+1.0f` = right or left depending on handedness).
   - Zero the game's legacy horizontal turn/drift fields (`look_yaw`, `aim_stick_x/y`, `look_delta_x/y`).
   - Write `move_y` (`W`/`S` or Left Stick Y) directly into the game's forward movement slot and `move_x` (`A`/`D` or Left Stick X) directly into the strafe movement slot.
   - **Diagonal Speed Compensation (e.g., PS2 FromSoftware / `twin_stick.c` `walk_for`):** If the target engine scales diagonals unevenly (`cos`/`sin` of `atan2(|walk|, |strafe|)`), compensate `walk` and `strafe` components so diagonal movement maintains full radial speed (`magnitude * top_speed`) instead of slowing or pulling toward an axis.
4. **3rd-Person Camera-Relative Movement:**
   - Left Stick / `WASD` moves forward/backward relative to the active camera yaw and strafes smoothly left/right via the game's native analog movement vector while zeroing legacy D-pad/C-button camera interference during active gameplay.

---

## 3. Mouse Look (`MKB` — Direct 1:1 Yaw & Pitch for 1st & 3rd Person)

1. **Effective Sensitivity Formula (`Controls_ComputeEffectiveMouseSens`):**
   - Slider range `[0.20f, 3.00f]`, default `mouse_sensitivity = 1.0f`.
   - Return `aiming ? (s * 0.80f) : s` (clamped `[0.05f, 5.0f]`).
2. **Calibrated 1:1 Yaw & Pitch Constants:**
   Match angular turn speed in **radians per mouse pixel** across engines so `1.0x` sensitivity produces the same 360° turn distance on the mousepad in both 1st-person aim and 3rd-person orbit:
   ```cpp
   // Exact calibrated match (equivalent to TWINE 2.4/3.0 binary-angle yaw and 0.0022/3.0 normalized pitch):
   constexpr float kMouseYawRadPerPx   = (2.4f / 3.0f) / 651.89862f;       // ~0.00122718 rad/px
   constexpr float kMousePitchRadPerPx = (0.0022f / 3.0f) * 1.57079632679f; // ~0.00115192 rad/px

   float eff = Controls_ComputeEffectiveMouseSens(mouse_sens, aiming);
   float x_sign = invert_look_x ? -1.0f : 1.0f;
   float y_sign = invert_look_y ? -1.0f : 1.0f;
   float yaw_delta_rad   = (mouse_dx * kMouseYawRadPerPx * eff * x_sign) / zoom_scale;
   float pitch_delta_rad = (-mouse_dy * kMousePitchRadPerPx * eff * y_sign) / zoom_scale;
   ```
   > **Sign Verification Rule:** Before finalizing a port, verify the target game's world convention: moving mouse **right** (`mouse_dx > 0`, with Invert X off) must rotate view/orbit clockwise (turn right), and moving mouse **up** (`mouse_dy < 0`, with Invert Y off) must raise pitch toward the sky (or orbit pitch correspondingly). Adjust only the base sign to match the engine's handedness while keeping magnitudes identical.
3. **Zero-Drift Pitch Sync & 3rd-Person Orbit Injection:**
   - **1st-Person:** Apply `yaw_delta_rad` directly to the actor/camera yaw angle and `pitch_delta_rad` directly to clamped pitch (`[-max_pitch, +max_pitch]`). If the game runs a pitch smoother (`approach(pitch, pitch_input * max_pitch)`), normalize `pitch_input` to match the updated `pitch` so the engine adds `0` drift on the next tick.
   - **3rd-Person (`MKB`):** Feed the exact same calibrated `yaw_delta_rad` and `pitch_delta_rad` directly into the 3rd-person camera orbit rig (or free-look yaw/pitch) while mouse capture is active, respecting lock-on/recenter and fixed camera volumes.

---

## 4. Twin-Stick Right-Stick Camera (`Modern` — 1st & 3rd Person)

Right Stick camera look mirrors mouse look under `Modern`: fine center precision, responsive stopping with zero spongy lag, optional sustained full-tilt rim acceleration for fast 180° turns, and full `Invert Camera X/Y` + `Twin-Stick Camera Sensitivity` parity.

### A. Circular Radial Deadzone (`ApplyRadialDeadzone`)
```c
void Controls_ApplyRadialDeadzone(float x, float y, float deadzone, float *out_x, float *out_y) {
    float cx = clampf_unit(x), cy = clampf_unit(y);
    float dz = (deadzone >= 0.0f && deadzone < 0.90f) ? deadzone : 0.15f;
    float mag = hypotf(cx, cy);
    if (mag <= dz || mag <= 1e-6f) {
        if (out_x) *out_x = 0.0f;
        if (out_y) *out_y = 0.0f;
        return;
    }
    const float kOuterCap = 0.96f;
    float span = kOuterCap - dz;
    float norm = (span > 1e-5f) ? ((mag - dz) / span) : 1.0f;
    if (norm > 1.0f) norm = 1.0f;
    float scale = norm / mag;
    if (out_x) *out_x = cx * scale;
    if (out_y) *out_y = cy * scale;
}
```
Circular deadzoning keeps diagonal camera sweeps uniform with no axial snap or corner over-speed.

### B. 1st-Person Twin-Stick — Direct Delta Path (Donor: *007 TWINE* / *Armorines*)
For engines where the port injects `yaw_delta` and `pitch_delta` directly into the camera angles (sharing the exact same targets as Mouse Look):
- **Progressive Cubic Curve:** `curve = 0.25f * mag + 0.75f * mag^3` preserves micro-aiming near center while ramping smoothly to full throw.
- **Fast Exponential Micro-Smoothing (`smooth_axis_exp`):** `tau = 0.025s` attack / `0.020s` release (snapping `< 0.002f` to `0.0f`) removes stick jitter without feeling sluggish.
- **Sustained Outer-Rim Boost:** When `!aiming && mag >= 0.90f`, ramp `boost_ramp` over `0.24s` (decaying over `0.08s` and resetting immediately on direction reversal `(rx * smooth_x) < -0.05f`) for up to `+55%` yaw turn rate (`yaw_boost = 1.0f + 0.55f * boost_ramp`).
- **ADS & Zoom Scaling:** `ads_scale = aiming ? 0.55f : 1.0f`, divided by active `zoom >= 1.0f`, scaled by `twin_stick_sensitivity` (`[0.20f, 3.00f]`), `x_sign = invert_x ? -1.0f : 1.0f`, `y_sign = invert_y ? -1.0f : 1.0f`, and `dt` clamped to `[0.001f, 0.050f]`.
  - Reference *007 TWINE* base rates: `kBaseYawRate = 2150.0f` (binary-angle units/sec), `kBasePitchRate = 1.50f` (normalized pitch/sec).

### C. 1st-Person Twin-Stick — Direct Speed-Cap Path (Donor: *King's Field IV* / *Eternal Ring* / *Shadow Tower Abyss* `twin_stick.c`)
For engines that drive turn and pitch through native angular speed limits (`top_turn`, `top_look`) rather than direct angle writes:
- Apply radial deadzone `0.15f` and power curves `WALK_CURVE = 1.0f` (Left Stick) and `LOOK_CURVE = 1.35f` (Right Stick).
- Multiply native console caps by the independent `stick_sensitivity` (defaulting to **`3.0f` — ~3x higher** than sluggish retro PS2/N64/PS1 turn caps, adjustable `0.5x–6.0x`):
  `out.turn = rx * limits.top_turn * stick_sensitivity` and `out.look = -ry * limits.top_look * stick_sensitivity` with **zero easing while driven**.
- **Twin-Stick Invert X & Y (`port_twin_stick_set_invert(invert_x, invert_y)`):** Store `invert_x` / `invert_y` in `twin_stick.c` (persisted in `userdata/settings.json` and editable in `F1 -> Controls`), flipping `rx = invert_x ? -right.x : right.x` and `ry = invert_y ? -right.y : right.y` in both `twin_stick_held()` and `twin_stick_speeds()` (plus `port_controls_invert_x()` / `port_controls_mouse_invert()` in PS2 camera bridge hooks such as `er_port_hooks.cpp`, `eg_port_hooks.cpp`, and `mich_port_hooks.cpp`).
- Track `DROVE_TURN` / `DROVE_LOOK` flags so the tick immediately after the stick returns to rest zeroes residual engine angular velocity (`game = 0.0f`) instead of coasting.

### D. 3rd-Person Twin-Stick Orbit (Donor: *Castlevania: Legacy of Darkness* `cvl_twin_stick_camera.cpp`)
For 3rd-person action-adventure games that originally used D-pad / C-button / shoulder-button camera rotation:
1. **Progressive Curve & Rim Turn Acceleration (`StepTwinStickCameraVel`):**
   ```c
   const float kBaseYawRadPerTick   = 0.095f; /* ~163 deg/s at 1.0x before rim boost (30 Hz) */
   const float kBasePitchRadPerTick = 0.062f; /* ~107 deg/s at 1.0x before rim boost (30 Hz) */
   const float kMaxYawRadPerTick    = 0.240f;
   const float kMaxPitchRadPerTick  = 0.160f;
   const float kAccelThreshold      = 0.72f;
   const float kAccelRampPerTick    = 0.085f;
   const float kAccelDecay          = 0.70f;
   const float kAccelMaxBoost       = 0.70f;  /* up to 1.70x on sustained full tilt */
   ```
   - Progressive cubic curve (`0.25 * r + 0.75 * r^3`) + smoothstep rim ramp above `0.72` throw (resetting immediately on direction reversal) + responsive velocity blend (`0.52` attack / `0.72` reversal / `0.50` release decay, snapping `< 0.0008f` to `0.0f`).
   - Apply `x_sign = cfg.invert_look_x ? +1.0f : -1.0f;` and `y_sign = cfg.invert_look_y ? +1.0f : -1.0f;` matching the target engine's coordinate handedness.
2. **Recomp / Engine Camera Hooks:**
   Hook the 3rd-person camera controller only when `is_modern_or_mkb_profile(prof) && is_free_third_person_ctrl(...)`:
   - **Manual Orbit Hook (replaces D-pad/C-button yaw orbit):** Write smoothed yaw velocity directly into the camera rig's yaw velocity, zero angular acceleration, and set the engine's yaw-output flag. Leave yaw velocity untouched while lock-on/recenter (`recenter_target`) is actively interpolating.
   - **Pitch-Hold Hook:** Integrate `g_custom_pitch = clamp(g_custom_pitch + pitch_vel, kPitchMinRad, kPitchMaxRad)` and sync both active and saved pitch while zeroing auto-target snap-back; reset smoother state cleanly on stage transitions, camera controller swaps, distance preset changes (`Close`/`Med`/`Far`), or recenter (`R` / `LB` / `R3`).
   - **First-Person Look Handoff:** When a 3rd-person game enters manual 1st-person look mode (`ctrl->mode == 2`), forward Right Stick `(rx, ry)` (with `Invert Camera X/Y` applied) or mouse look seamlessly into 1st-person aiming.

### E. Right-Stick -> C-Buttons Fallback (Donor: *Armorines* / *Body Harvest* / *Jet Force Gemini*)
For N64 ports where Right Stick currently routes into `C_LEFT`/`C_RIGHT`/`C_UP`/`C_DOWN` until dedicated free-camera hooks are wired:
- Apply `rx = cfg->invert_look_x ? -in->rx : in->rx;` and `ry = cfg->invert_look_y ? -in->ry : in->ry;` before thresholding `c_stick_threshold` in `Modern` mode so both `Invert Camera X` and `Invert Camera Y` work universally from day one.

---

## 5. Auto-Level & Auto-Follow Suppression

1. **1st-Person Auto-Level / `Look Ahead` / `Look Spring` Suppression:**
   - Only suppress while `MKB` or `Modern` is active (never mutate `Classic` console behavior).
   - Save the original option byte/flag when entering `MKB` or `Modern`, force it to `0` (`Off`) every frame while active, and restore the saved value when switching back to `Classic`.
   - Clear any engine `RESET_LOOK` / `look_center` button bit on active `MKB` / `Modern` frames and force spawn-time or slope-time auto-level states (e.g., `lean_state == 3` in *TWINE*, `profile->auto_center` in Turok-engine games) off so manual pitch holds immediately from frame 1.
2. **3rd-Person Auto-Follow Suppression & Yielding:**
   - Skip automatic behind-character yaw centering and pitch snap-back while in free 3rd-person gameplay so strafing left/right keeps the camera rock steady instead of fighting the player's Right Stick / mouse aim.
   - Immediately yield camera control to lock-on/recenter (`R` / `LB` / `R3`), zoom presets, fixed camera volumes, cutscenes, first-person look, and pause/dialogue menus.

---

## 6. Gameplay Mouse Capture, Menu Release & `F1 -> Controls` Parity

Drive SDL relative mouse mode using an authoritative **5-layer capture predicate** (`Controls_ShouldCaptureRelativeMouse`) + multi-signal engine classifier (full menu hover spec in `blueprints/universal-menu-mouse-ux.md` and GDDS `303`):

```cpp
// Host gate (all 5 must be true to lock mouse for raw gameplay look)
bool want_capture = (profile == PROFILE_MOUSE_KEYBOARD)
                 && !overlay_open          // F1 / F12 overlay closed
                 && window_focused         // SDL_WINDOW_INPUT_FOCUS && !SDL_WINDOW_MINIMIZED
                 && in_active_gameplay     // game_mode==INGAME && !demo && !cutscene && input_ready && player_alive
                 && !in_any_menu;          // no menu controller, menu actor, or menu flag active

if (want_capture != s_relative_mouse) {
    s_relative_mouse = want_capture;
    SDL_SetRelativeMouseMode(want_capture ? SDL_TRUE : SDL_FALSE);
    if (want_capture) {
        Controls_FlushMouseDelta();        // drop stale menu motion before frame 1 aim
        SDL_ShowCursor(SDL_DISABLE);
    } else {
        SDL_GetMouseState(&mx, &my);
        Controls_FeedMousePosition((float)mx, (float)my, win_w, win_h);
        Cursor_NoteActivity();
    }
}
```

- **Transition Click-Through Latch:** When transitioning `menu -> gameplay`, snapshot `mouse_lmb_held` / `mouse_rmb_held` and suppress `fire_held` / `aim_held` until the player physically releases the button used to click the menu item.
- **Centered 4:3 Projection & Menu Mouse UX:** Enable Windows `DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2` before `SDL_Init` and wire `blueprints/universal-menu-mouse-ux.md` so hover/click/wheel works across all 4 control profiles (`Modern`, `Classic`, `MKB`, `Custom`).
- **`F1 -> Controls` Overlay Parity (`port/overlay/overlay.cpp` & `settings.c`):**
  - Expose two **separate** sensitivity sliders — `Mouse Sensitivity` and `Stick Sensitivity` — alongside **`Invert Camera X`** (`invert_look_x` / `invert_x`), **`Invert Camera Y`** (`invert_look_y` / `invert_y`), `Stick Deadzone`, `Trigger Threshold (LT/RT)`, `Controller Rumble`, `Classic Controls`, and `Use Custom Bindings` in `F1 -> Controls`, persisted independently under `"controls"` in `userdata/settings.json`.
  - If the original console options menu lacks X/Y camera inversion, `F1 -> Controls` guarantees universal X and Y inversion parity across both `MKB` and `Modern` twin-stick.

---

## 7. Verification Checklist

1. **Unit Tests (`tests/test_controls.c`):**
   - Smart Control Filter resolves controller input to `Modern` (default) or `Classic` when `classic_controls` is ON, and auto-switches to `MKB` on mouse/keyboard activity.
   - In gameplay (`menu_mode == false`): `WASD` and Left Stick produce decoupled forward/back + strafe without yaw contamination; Right Stick stays isolated from legacy `OSContPad` movement axes and obeys radial deadzone, progressive curve, and `Invert Camera X/Y`.
   - In menu mode (`menu_mode == true`): Left Stick maps to `DPAD_*` and menu Confirm/Cancel stay intact.
   - `mouse_sensitivity`, `twin_stick_sensitivity`, `invert_look_x`, `invert_look_y`, and `classic_controls` persist cleanly across `port_settings_save` / `port_settings_load`, and `twin_stick_test.c` verifies `port_twin_stick_set_invert(invert_x, invert_y)` on both `twin_stick_held` and `twin_stick_speeds`.
2. **Runtime Verification (`MKB` + `Modern` + `Classic`):**
   - **`MKB`:** Cursor auto-captures in gameplay and releases on Pause / `F1` / Menus; `WASD` moves forward/back and strafes cleanly; mouse rotates yaw/pitch at `1.0x`, slows while aiming (`80%`), respects `Invert X/Y`, and never drifts back to center.
   - **`Modern` (Twin-Stick):** Left Stick moves/strafes cleanly without auto-follow fight (3rd-person) or legacy turn drift (1st-person); Right Stick orbits/looks smoothly with crisp stop on release, rim boost on full tilt, ADS slowdown, and `Invert X/Y`; lock-on/recenter, cutscenes, pause, and 1st-person look handoffs yield cleanly.
   - **`Classic`:** Toggling `Classic Controls` ON in `F1 -> Controls` restores 1:1 authentic console movement, camera, and saved `Look Ahead` / `Look Spring` behavior with zero modern overrides.
