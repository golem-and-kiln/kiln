# Golem — SteamOS / Linux Handheld Quickstart

## 1. Install Golem on Steam Deck

### Option A: One-Click GUI (Zero Konsole)
1. Switch to **Desktop Mode** (**STEAM → Power → Switch to Desktop**).
2. Download and extract `Golem-v0.1.0-beta-linux-x64.tar.gz` into a permanent folder (for example `~/GolemApp/`) using Dolphin (*Right-click → Extract*).
3. Open the extracted folder and **double-click `Install Golem.desktop`**.
   - It automatically marks permissions, registers **Golem** in Steam's app list + your Desktop Menu, and launches Golem.

### Option B: One-Line Konsole Installer
Open Konsole in Desktop Mode and run:
```bash
curl -fsSL https://github.com/Golem-and-Kiln/golem/releases/download/golem-v0.1.0-beta/install-steamdeck.sh | bash
```
This downloads, verifies SHA-256, extracts to `~/GolemApp/` (or keeps existing `~/GolemPlayApp/` on upgrades), and registers **Golem** for Steam automatically while keeping `~/Golem/ROMs` (or `~/GolemPlay/ROMs`), `Saves`, and `controls` completely untouched.

*(Manual script fallback: inside the extracted folder run `./install_golem.sh`.)*

## 2. Add to Steam & Switch to Gaming Mode
1. Still in Desktop Mode, open **Steam → Games → Add a Non-Steam Game to My Library…** (or click **Add Steam Shortcut** inside Golem's first-run prompt / **Settings → General**).
2. Check **Golem** in the list and click **Add Selected Programs**.
3. Switch back to **Gaming Mode** and launch **Golem**.
   - Steam Input maps your handheld controls to Xbox/XInput automatically.

## 3. Drop ROMs & Play (`~/Golem/ROMs/`)
1. Open **Settings → General → Open ROMs Folder** (`~/Golem/ROMs/` or `~/GolemPlay/ROMs/` on upgraded installs).
2. Drop your retail ROMs/ISOs (`.z64`, `.v64`, `.n64`, `.iso`, `.chd`, `.bin`/`.cue`, `.img`) into that folder.
3. Golem performs a strictly **read-only** appraisal (reading headers/serials + titles without dumping, extracting, or modifying your ROMs) and automatically pairs them with matching catalog projects.
4. Open a port from **Catalog** to **Download**, then hit **Play**! On the first Windows PC port launch, Golem automatically prompts to download **`proton-latest`** (GE-Proton x86_64) into `proton/`.

## 4. Reporting Bugs (Developer Mode)
- In-game Quick Menu (**F1** or **Select+Start**) and Golem's **Developer Mode** keep bug reporting strictly scoped for developers connected to **Kiln** over wireless/wired LAN.
- Whenever your handheld is linked with **Kiln** on your PC, crash reports and bug bundles sync cleanly to Kiln automatically.

## 5. Developer Mode: Wireless & Wired (USB-to-Ethernet) PC Sync
- Everyone uses the default public **`Golem-and-Kiln`** GitHub catalog automatically (no GitHub PAT or token setup needed).
- Enable **Settings → Developer → Developer Mode** to sync directly with **Kiln** on your PC:
  - **Wireless**: Pair via 6-digit PIN on your local network or enter your PC's IP.
  - **Wired (USB-to-Ethernet)**: Connect directly using a USB-to-Ethernet adapter or USB-A to USB-C data cable (`CDC-NCM 169.254.77.2`) when wireless isn't available. Your settings stay saved, and turning off Developer Mode or Wired mode hides local PC catalog options while keeping installed games in **My Library**.

## 6. Sacred Storage (`~/Golem/`)
- `ROMs/` — Read-only ROM/ISO vault (drop ROMs directly or per-game subfolder)
- `Saves/` — Active per-game memcard saves (never overwritten by RC/app updates)
- `controls/` — Per-game KB/Mouse & Controller bindings
- `releases/` — Installed game builds + `mods/`
