<div align="center">
  <img src="../Assets/golem-play-logo.png" alt="Golem Play Logo" width="128" />
  <h1>Golem Play</h1>
  <p>Controller-first companion launcher for Windows and SteamOS / Linux handhelds.</p>
</div>

---

**Golem Play** (`src/Golem.Play/`, compiled to `Golem.Play` / `Golem.Play.exe`) is the frontend companion app built for **SteamOS**, **Linux handhelds** (Steam Deck, Legion Go S), and **Windows** living-room/desktop setups.

## Responsibilities
- **Library & Catalog Views**: Separated, responsive `16:10` / `1200p`-balanced cover grid with a fixed-position switcher button (`Switch to Catalog` / `Switch to Library`).
- **One-Click Port Installs & Updates**: Downloads compiled PC port builds, tracked `mods/`, metadata, and artwork from **Golem Build** (and self-updates via GitHub Releases / LAN).
- **Sacred Local Storage**: Keeps retail ROMs/ISOs (`ROMs/`), active saves (`Saves/`), and custom control bindings (`controls/`) separate from downloaded app/port releases (`releases/`).
- **GE-Proton Management (Linux / SteamOS)**: Downloads and manages `GE-Proton` runtimes and registers `golem-play.desktop` for Steam Non-Steam Game integration.
- **Click-to-Bind Controls & Developer Diagnostics**: Live Xbox glyph / keyboard remapping plus optional Developer Mode log/save bug-bundle submission back to **Golem Build**.

## Build & Run
```bash
dotnet build src/Golem.Play/Golem.Play.csproj
dotnet run --project src/Golem.Play/Golem.Play.csproj
```
