# Golem Play — SteamOS / Linux Handheld Quickstart

## 1. Install Golem Play on Steam Deck

### Option A: One-Click GUI (Zero Konsole)
1. Switch to **Desktop Mode** (**STEAM → Power → Switch to Desktop**).
2. Download and extract `GolemPlay-v0.1.0-beta-linux-x64.tar.gz` into a permanent folder (for example `~/GolemPlayApp/`) using Dolphin (*Right-click → Extract*).
3. Open the extracted folder and **double-click `Install Golem Play.desktop`**.
   - It automatically marks permissions, registers **Golem Play** in Steam's app list + your Desktop Menu, and launches Golem Play.

### Option B: One-Line Konsole Installer
Open Konsole in Desktop Mode and run:
```bash
curl -fsSL https://github.com/sheeshfr-mods/golem/releases/download/golem-play-v0.1.0-beta/install-steamdeck.sh | bash
```
This downloads, verifies SHA-256, extracts to `~/GolemPlayApp/`, and registers **Golem Play** for Steam automatically (keeping `~/GolemPlay/ROMs`, `Saves`, and `controls` untouched on upgrades).

*(Manual script fallback: inside the extracted folder run `./install_golem_play.sh`.)*

## 2. Add to Steam & Switch to Gaming Mode
1. Still in Desktop Mode, open **Steam → Games → Add a Non-Steam Game to My Library…**
2. Check **Golem Play** in the list and click **Add Selected Programs**.
3. Switch back to **Gaming Mode** and launch **Golem Play**.
   - Steam Input maps your handheld controls to Xbox/XInput automatically.

## 3. Drop ROMs & Play (`~/GolemPlay/ROMs/`)
1. Open **Settings → General → Open ROMs Folder** (`~/GolemPlay/ROMs/`).
2. Drop your retail ROMs/ISOs (`.z64`, `.v64`, `.n64`, `.iso`, `.chd`, `.bin`/`.cue`, `.img`) into that folder.
3. Golem Play performs a strictly **read-only** appraisal (reading headers/serials + titles without dumping, extracting, or modifying your ROMs) and automatically pairs them with matching catalog projects.
4. Download a port from **Catalog** and hit **Play**! On the first Windows PC port launch, Golem Play automatically prompts to download **`proton-latest`** (GE-Proton x86_64) into `~/GolemPlay/proton/`.

## 4. Reporting Bugs
- In-game Quick Menu (**F1** or **Select+Start**) includes **Report Bug** right on the front menu: it returns to the game, captures the very first newly rendered frame + notes (20s audio is unchecked by default), and saves a `.zip` bug bundle.
- Whenever your Steam Deck is paired with **Golem Build** (LAN or USB-C), bug bundles automatically sync back over wireless reverse-pull when you exit the game.

## 5. Developer Mode: Wireless & Wired (USB-to-Ethernet) PC Sync
- Everyone uses the default public **`sheeshfr-mods`** GitHub catalog automatically (no GitHub PAT or token setup needed).
- Enable **Settings → Developer → Developer Mode** to sync directly with **Golem Build** on your PC:
  - **Wireless**: Pair via 6-digit PIN on your local network or enter your PC's IP.
  - **Wired (USB-to-Ethernet)**: Connect directly using a USB-to-Ethernet adapter or USB-A to USB-C data cable (`CDC-NCM 169.254.77.2`) when wireless isn't available (such as at work). Your settings stay saved, and turning off Developer Mode or Wired mode hides local PC catalog options while keeping installed games in **My Library**.

## 6. Sacred Storage (`~/GolemPlay/`)
- `ROMs/` — Read-only ROM/ISO vault (drop ROMs directly or per-game subfolder)
- `Saves/` — Active per-game memcard saves (never overwritten by RC/app updates)
- `controls/` — Per-game KB/Mouse & Controller bindings
- `releases/` — Installed game builds + `mods/`
