---
id: 4-quick-slots
title: 4 Quick Slots
category: Gameplay / HUD
platforms: all
genre: Gameplay
donor_game: Far Cry / King's Field IV / Silent Hill
donor_port_rel: Published/kf4ps2-golem
summary: Diegetic 4-slot quick-access bar anchored bottom-center by default — instant 1-4 keyboard and D-Pad Up/Right/Down/Left use/equip, auto-populate on pickup, depletion reconciliation, centered 4-slot inventory picker, and per-save persistence.
tags: all, n64, ps1, ps2, pc, hud, quick-use, quick-slots, hotbar, inventory, dpad, diegetic, bottom-center, consumables, weapons
---

# 4 Quick Slots

Diegetic 4-slot quick-access hotbar for consumables, healing items, tools, or sidearms across all platforms (`N64`, `PS1`, `PS2`, `PC`). Anchored **bottom-center** by default for instant glanceability on desktop monitors and handhelds, it lets players trigger slots `1`–`4` directly with keyboard keys `1`–`4` or controller **D-Pad (`Up` / `Right` / `Down` / `Left`)**, auto-populates new pickups into empty slots, reconciles depleted items cleanly, and provides an in-inventory **4-slot assignment picker** with per-save persistence.

> **Core vs. Tracked Mods:** As a gameplay/HUD enhancement, 4 Quick Slots belongs in a siloed `mods/4_quick_slots/` folder (or the game's mod workspace) per [`agent_docs/PC_PORT_WORKFLOW.md`](../agent_docs/PC_PORT_WORKFLOW.md) — never mixed into a pure vanilla baseline.
>
> **Verified Donor Implementations:**
> - **Far Cry (PC / CryEngine 1):** `R:\PC Games\Far Cry\mods\Scripts\Default\Hud\InventoryGrid.lua` (`DrawQuickSlotHudBar`, `SyncFixedQuickSlots`, `quickSlotMemory[1..4]`, bottom-center anchor `startX=302, barY=562` on `800×600` virtual canvas, vehicle/turret safety guard)
> - **King's Field IV (PS2):** `Published/kf4ps2-golem/port/include/port/quick_slots.h`, `port/platform/quick_slots.c`, `game/quick_slots.c`, `port/overlay/quick_slots_view.cpp`, `tests/quick_slots_test.c`
> - **Silent Hill (PS1):** `Published/sh1ps1-golem/pc_port/include/pc_quick_slots.h`, `pc_port/src/pc_quick_slots.c`, `src/bodyprog/sys/joy.c`

---

## Blueprint Checklist

- **Bottom-Center Default HUD Bar:** Four compact diegetic sockets centered along the bottom safe margin by default (with optional Bottom-Left or Bottom-Right fallback only when native subtitles, boss bars, or prompts occupy bottom-center).
- **Diegetic Native Styling & Real Icons:** Matches each game's native HUD framing, materials, and typography — never generic flat UI boxes — while drawing real game item icons, bespoke input medallions/corner plates, and outlined stack counts or equipped highlights.
- **Dual PC + Controller Activation (`1–4` Direct on PC, `LB`/`RB` Cycle + `X` Use or `D-Pad` on Controller):** Keyboard `1`–`4` stay reserved for instant direct slot activation on PC (`ACTION_QUICK_SLOT_1..4`), while controller either cycles the focused slot (`LB` = previous left, `RB` = next right, `X` = use focused slot) or maps `D-Pad Up/Right/Down/Left` directly when triggers/shoulders are already occupied — keeping full menu navigation everywhere outside gameplay.
- **Focused Slot Emphasis Without Overlap:** In focus/cycle mode, render the focused active slot (`active`) slightly **larger** with an emphasized highlight border and the 3 unfocused slots slightly **smaller**, stepping X positions sequentially by each slot's exact size + `gap` (bottom- or center-aligned) so nothing ever overlaps.
- **Gameplay-Only Bar + Separate Diegetic Assignment Menu:** The 4 Quick Slots HUD bar is **strictly gameplay-only** and hides completely in pause, options, title, and other menus. When the player chooses to assign an eligible item from the inventory, open a **separate diegetic Quick Slot Assignment menu** inside the game's menu system (zero permanently visible hotbars or floating plaques cluttering the pause screen).
- **Auto-Populate & Depletion Reconciliation:** Picking up eligible items automatically fills the first empty slot with a pickup flash, and depleted/unowned items clear cleanly (or optionally remember their last assigned slot via `slotMemory`).
- **Per-Save Persistence & Gameplay Safety Gates:** Saves slot assignments per memory-card slot and quick-save/load without cross-save bleed, and blocks slot triggers during menus, cutscenes, fades, deaths, cooldowns, or vehicle/turret locks.

---

## 1. HUD Placement (Bottom-Center Default) & Diegetic Presentation

### A. Anchor & Safe-Frame Geometry
Default the 4-slot bar to **Bottom-Center** inside the port's widescreen-safe HUD rectangle `(safe_x, safe_y, safe_w, safe_h)`:

```c
float bar_w   = 4.0f * sq_size + 3.0f * gap;
float start_x = floorf(safe_x + (safe_w - bar_w) * 0.5f);
float bottom_y = floorf(safe_y + safe_h - bottom_margin);
```

- **Resolution, Focus Scaling & Zero-Overlap Layout:** Scale sizes proportionally from the game's reference height (e.g., integer pixel scale `max(1, roundf(vpH * scaleFactor))` for pixel-art/PS1 HUDs, or `floorf(30.0f * (ph / 448.0f))` base scale for HD/PS2 ImGui HUDs) so the bar stays compact and readable from `720p` to `4K` across `4:3`, `16:9`, and `21:9`. When using focus cycling (`active` `0..3`), render the focused slot slightly larger (e.g. `focused_size = floorf(35.0f * s)`) and unfocused slots slightly smaller (e.g. `unfocused_size = floorf(26.0f * s)`), advancing `cur_x += slot_size + gap` strictly sequentially and bottom-aligning `sy0 = bottom_y - slot_size` so adjacent sockets, frames, icons, and badges **never overlap**.
- **Optional Fallback Anchors:** Support a config/style fallback to `Bottom-Left` (used in *King's Field IV* and *Silent Hill*) or `Bottom-Right` only if a game's native subtitles, boss health bar, or interaction prompts collide directly with bottom-center.

### B. Slot Anatomy & Visual Feedback
Render each of the 4 sockets in strict painter order:
1. **Diegetic Socket Frame:** Match the game's native HUD craft (never generic flat rectangles):
   - *King's Field IV:* Relic-metal bezel sampled from `gage.tx2` with mitered inner shadow and subtle glass sheen, slightly dimmed when empty (`0.78` RGB / `0.84` alpha).
   - *Silent Hill:* Integer-scaled PS1 pixel canvas with L-corner brackets, CRT scanline modulation, Bayer-dithered gradient fill, and deep blue active-equipped glow.
   - *Far Cry:* Compact `38×18` (`800×600` virtual) tactical slots tucked cleanly beneath the centered HP and Armor Plate bars, keeping empty/zero-count icons visible at `0.42` alpha as ghost reminders.
2. **Real Native Item Icon:** Inset `~10–12%` inside the socket, sourced directly from the game's own item icon textures/models (`menu/select2/iNNNN.mod`, PSX inventory TIMs, or HUD DDS/TGA icons).
3. **Keybind / D-Pad Corner Plate:** Small bottom-left plate showing the active keyboard bind (`1`..`4`) or controller D-Pad glyph/label.
4. **Top-Right Counter / Active State:** Outlined stack quantity (drawn *after* the icon so it overlaps cleanly) for consumables, or an active/equipped border highlight when a weapon/tool slot is currently held.
5. **Dual Feedback Flashes & Fade Sync:**
   - **Use Flash:** Warm amber/gold highlight (`~0.40s` / `18` vblanks) when triggered in gameplay.
   - **Pickup Flash:** Cool cyan/teal border pulse (`~0.90s` / `28` vblanks) when a new pickup auto-populates a slot.
   - **Alpha Sync (Strictly Gameplay-Only):** Multiply total bar opacity by the engine's live HUD fade alpha and hide the 4-slot HUD bar **completely** (`alpha = 0`) whenever paused, in menus (including the Item/Inventory screen), dead, or during cutscenes/fades. Never keep the quick-slot bar permanently visible over menus.

### C. Diegetic Visual Craft (All Port-Rendered HUD Elements)
Apply **strong diegetic visual integration** not only to the 4 Quick Slots bar, but also to every companion custom HUD element added in the port (boss health bars, conditional status callouts, inventory assignment plaques, and centered pickers):

- **World-Native Materials & Framing:** Construct borders, molding, finials, rivets, and recessed wells to feel physically carved or forged inside the game's world:
  - *Gothic / Dark Fantasy (e.g., Castlevania, King's Field IV):* Hammered wrought iron, tarnished antique brass/bronze, chamfered stone bezels, corner studs/rivets, spearpoint finials, and aged parchment serif typography.
  - *Tactical / Sci-Fi / Espionage (e.g., Far Cry, GoldenEye, TWINE):* Brushed anodized metal, hairline reticle ticks, subtle scanline/phosphor glows, and stencil/monospace readouts.
  - *Survival Horror (e.g., Silent Hill):* Low-res integer-scaled pixel canvas, L-corner brackets, Bayer-dithered gradients, and subtle CRT grit.
- **No Generic Modern UI Boxes:** Never leave flat rounded dark-gray ImGui rectangles, mismatched sans-serif labels, or hard-edged rectangular backing vignettes floating over the game. Use feathered shadow bands, recessed gradients, and multi-offset ink drop shadows for legibility instead of boxy cards.
- **Text-Only Conditional Status Callouts:** Keep peripheral status indicators (e.g., Poison, Curse, Vampire) hidden during normal/good state and render them as clean diegetic text only when active — zero permanent clutter boxes.
- **Aspect-Relative Zero-Overlap Harmony:** Anchor and size every custom widget proportionally from live viewport `(W, H)` and aspect ratio across `4:3`, `16:10`, `16:9`, and `21:9`, repositioning cleanly between gameplay and pause/inventory screens so neither custom nor native HUD elements ever overlap.

---

## 2. Three-Layer Architecture & Slot State Machine

Keep game internals cleanly separated from slot state and rendering (modeled on *King's Field IV*):

1. **Layer 1 — Pure Platform State Machine (`quick_slots.h` / `quick_slots.c`):**
   - Zero game-struct headers; unit-testable in isolation.
   - Owns `QuickSlots { int items[4]; int active; }` and deterministic operations:
     - `find(item)` -> returns slot `0..3` or `-1`
     - `count()` -> returns occupied slot count (`0..4`)
     - `set(slot, item)` -> clears `item` from any other slot first (automatic deduplication when moving an item between slots), then writes `items[slot] = item`
     - `add(item)` -> ignores if already assigned; otherwise places in the first empty slot (`items[i] <= 0`)
     - `remove(item)` -> clears the slot holding `item`
     - `reconcile(counts, max_items, is_eligible)` -> clears any slot whose item is `<= 0`, unowned (`counts[id] == 0`), ineligible, or duplicated
     - `on_pickup(item)` -> calls `add(item)`
     - `serialize` / `parse` -> deterministic key-value text persistence with duplicate rejection
2. **Layer 2 — Game / Engine Bridge (`game/quick_slots.c`):**
   - **Eligibility Classifier (`QuickSlots_IsEligible`):** Defines which items belong on the bar (e.g., *KF4*: consumables only; *Silent Hill*: owned weapons + healing items; *Far Cry*: bandages, armor plates, binoculars, CryVision).
   - **Inventory Delta Sync (`sync_inventory(allow_pickup)`):** Tracks `prev_counts[]` across frames; on a newly acquired eligible item while `allow_pickup` is true, calls `on_pickup` and triggers that slot's pickup flash. Always runs `reconcile` so consumed/dropped items vacate immediately.
   - **Action Dispatch:** Reads pressed slot `0..3`, verifies gameplay gate + item cooldown, and injects the game's native use/equip command (e.g., `game_status.item_to_use = item; game_status.bit6 = TRUE;` in *KF4*, `TriggerWeaponEquip` / `TriggerHealItem` in *Silent Hill*).
   - **Snapshot Publisher:** Publishes read-only HUD and Menu structs (`items`, `counts`, `names`, `icon_ids`, `alpha`, `vblank` / flash timers) once per frame.
3. **Layer 3 — Diegetic View (`quick_slots_view.cpp` / `pc_quick_slots.c`):**
   - Reads the published snapshots only; never mutates game memory directly during rendering.

### Choosing Slot Assignment Mode: Assignable vs. Role-Memory
- **Mode A — Player-Assignable Fixed Slots (*KF4* & *Silent Hill*):** Any eligible item can be pinned to any slot `1..4` via the inventory star picker, auto-fills empty slots on pickup, and clears the slot when depleted (`count == 0`). Best for RPGs and survival horror with varied consumables/weapons.
- **Mode B — Fixed-Role / Slot-Memory Bar (*Far Cry* `quickSlotMemory[1..4]`):** Reserves fixed slot roles (`1 = Bandage`, `2 = Armor Plate`, `3 = Binoculars`, `4 = CryVision`) and remembers the item ID when `count == 0` so re-acquiring the item restores it into its exact original slot automatically. Best for tactical shooters with fixed utility gadgets.

---

## 3. Inventory Assignment UX (Separate Diegetic Assignment Menu)

Keep the game's native pause/inventory menu **clean and uncluttered** (zero always-on quick-slot bars or bulky floating plaques sitting over menus). Provide a quiet diegetic prompt only when an eligible item is highlighted, and open a **separate diegetic Quick Slot Assignment menu** inside the game's menu system on demand:

1. **Quiet On-Demand Prompt (Not Always-On Plaques):**
   - When the player highlights an eligible item on the **Item / Inventory** sub-screen (and NOT on Pause Root, Options, or Quit), show a single subtle world-native text prompt (e.g., `Y : Assign to Quick Slot` / `F / Right-Click : Assign to Quick Slot`) — or compact inline star badge on list-based inventories — without persistent corner boxes or keeping the gameplay hotbar visible.
2. **Separate Diegetic 4-Slot Assignment Menu:**
   - Pressing the quick-slot bind (`Y`/`Triangle`, `F`, or right-click / prompt click) opens a **separate, full diegetic Quick Slot Assignment menu** styled in the game's native materials and typography (e.g., aged parchment folio with wrought-iron/brass molding in gothic titles) displaying all 4 slots (`1..4` / `D-Pad Up/Right/Down/Left`), each slot's current item icon, name, count (`Empty` if vacant), `N / 4` tally, Clear action, and Return action.
   - **Controls Inside Assignment Menu:** Support mouse hover + `LMB` assign / `RMB` clear or return, keyboard `1`–`4` / `Left`–`Right` / `Enter` / `Del` / `Escape`, and gamepad `D-Pad` / `LStick` `Left`–`Right` + `Confirm` (`A`/`Cross`) + `Clear` (`X`/`Square`) + `Return` (`B`/`Circle`).
   - **Input Isolation:** While `picker_open` is true, consume and mask all navigation/confirm/cancel bits (`PAD_UP/DOWN/LEFT/RIGHT/CROSS/CIRCLE/TRIANGLE`) so the underlying inventory screen never scrolls or uses an item behind the menu.

---

## 4. Input Contract (`1`–`4` Keyboard + D-Pad Controller & Gameplay Gate)

### A. Dual Input Bindings (`1–4` Keyboard + `LB`/`RB` Cycle & `X` Use — or `D-Pad` Alt)
- **PC Keyboard (Reserved):** Keys `1`, `2`, `3`, `4` (or `ACTION_QUICK_SLOT_1..4`) always stay direct one-press slot triggers.
- **Controller (Recommended Focus-Cycle Layout, e.g. *King's Field IV*):**
  - `LB` (`Left Shoulder` / `L1`): Shift focus **left** (`active = (active + 3) % 4`) with subtle audio/visual feedback (`ACTION_QUICK_SLOT_PREV`)
  - `RB` (`Right Shoulder` / `R1`): Shift focus **right** (`active = (active + 1) % 4`) (`ACTION_QUICK_SLOT_NEXT`)
  - `X` (`West Face Button` / `Square`): Use/equip the currently focused slot (`items[active]`) (`ACTION_QUICK_SLOT_USE`)
- **Controller Alternative (`D-Pad` Direct — *Silent Hill* / Legacy Layout):** When shoulder/face buttons are committed to other core combat actions:
  - `D-Pad Up` -> **Slot 1**, `D-Pad Right` -> **Slot 2**, `D-Pad Down` -> **Slot 3**, `D-Pad Left` -> **Slot 4**

### B. D-Pad Movement Isolation & Edge-Sampling Hygiene
1. **Strip Gameplay D-Pad Locomotion:** When 4 Quick Slots is active during gameplay (`inGameplay == true`), clear physical controller `D-Pad` movement flags before the engine's movement/analog-to-digital step so pressing D-Pad triggers slots `1`–`4` with **zero** character walking/turning.
   - Preserve keyboard arrow keys / `WASD` on the keyboard word (check that the matching keyboard key is not held before clearing a directional bit).
   - Keep controller D-Pad **100% active** whenever `!inGameplay` (Title, Pause, Inventory, Map, Options, F1 Overlay, 4-Slot Picker).
2. **Sample Edges Before Early Returns:** Read raw key/D-Pad states and update `s_prevDpad[0..3]` / `s_prevKey[0..3]` **at the top of the per-frame update before any early `return`**, and clear latched slot requests whenever leaving gameplay. Otherwise holding D-Pad in the inventory or pause menu fires a phantom item use on the first frame back in gameplay.

### C. Strict Gameplay Activation Gate
Trigger a slot **only** when ALL safety predicates pass:
- Active gameplay state (`!paused`, `!in_any_menu`, `!overlay_open`, `!picker_open`, `!confirm_dialog_open`)
- Player alive (`hp > 0`), input enabled (`!disable_control`), and `!demo_mode`
- No active cutscene, scripted scene, screen fade, map/room transition, or automap/full-map overlay
- Native item-use / weapon-equip cooldown ready (never interrupt an in-progress heal, reload, or swing)
- Not driving a vehicle or operating a mounted turret (`!player.theVehicle && !player.current_mounted_weapon`, preventing weapon-slot/clip corruption as proven in *Far Cry*)

---

## 5. Per-Save Persistence & Save-State Hygiene

1. **Per-Save Slot Isolation:** Never store one global quick-slot file across separate playthroughs:
   - *KF4 Pattern:* Maintain `userdata/quick_slots/live.txt` plus per-save sidecars (`card_NN.txt` for memory card saves, `quick_*.txt` for `F5`/`F9` save states), written atomically via temp-file + replace (`MoveFileEx` / `rename`). Hook `OnNewGame` (reset empty), `OnCardSave` (copy `live` -> `card_NN`), `OnCardLoad` (copy `card_NN` -> `live` and set `reloaded` flag), `OnQuickSave`/`OnQuickLoad`, and `OnReturnToTitle`.
   - *Silent Hill / Far Cry Pattern:* Persist `slot0..slot3` alongside save data or in `User Data/Save/quick_slots.txt`, resetting/reloading cleanly when `gameplayTimer` jumps backwards on reload or New Game.
2. **Mandatory Load Reconciliation:** Immediately after any save load or quick-load, clear stale key latches, close any open picker, snapshot `prev_counts[]` from the loaded inventory (so loaded items do not trigger pickup flashes), and run `reconcile()` before frame 1 renders.

---

## 6. Verification Checklist

1. **State-Machine Unit Tests (`tests/quick_slots_test.c`):**
   - `set()` assigns exact slot `0..3` and removes duplicate occurrences when moving an item between slots.
   - `add()` fills the first empty slot and returns `0` (no overwrite) when all 4 slots are full.
   - `reconcile()` clears depleted (`count == 0`), ineligible, and duplicate IDs while clamping `active` to `0..3`.
   - `serialize()` / `parse()` round-trips cleanly and rejects corrupt or duplicate entries.
2. **Runtime Verification:**
   - **Bottom-Center Alignment:** Bar sits centered along the bottom safe margin across `4:3`, `16:9`, and `21:9` (`720p`–`4K`) and hides cleanly during menus, fades, cutscenes, and pause.
   - **Input Isolation & Focused Scaling:** Keyboard `1`–`4` remain direct triggers; controller `LB`/`RB` cycle the focused slot (`0..3` wrap-around) and `X` uses the focused slot (or `D-Pad` direct triggers with zero character movement); focused slot renders slightly larger and unfocused slots slightly smaller with zero overlap; holding cycling/use/D-Pad while exiting a menu never triggers a phantom use; `LB`/`RB`/`B`/`D-Pad` still navigate all menus and the centered 4-slot picker cleanly.
   - **Diegetic Harmony, Menu Cleanliness & Zero Overlap:** Quick slots and companion HUD elements (boss bars, conditional status text, separate assignment menu) use world-native materials, typography, and crafted framing (zero flat generic ImGui boxes), hide completely in menus (with assignment handled in a separate diegetic menu on demand), and never overlap native UI or each other across `4:3`, `16:10`, `16:9`, and `21:9`.
   - **Inventory & Persistence:** Picking up an eligible item auto-fills the first empty slot with a pickup flash; consuming the last charge clears (or dims in `slotMemory` mode); saving/loading different slots preserves each save's own 4-slot layout without cross-save bleed.
