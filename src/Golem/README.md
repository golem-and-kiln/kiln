<div align="center">
  <img src="../Assets/golem-logo.png" alt="Golem Logo" width="128" />
  <h1>Golem</h1>
  <p>Controller-first companion launcher for Windows and SteamOS / Linux handhelds.</p>
</div>

---

**Golem** (`src/Golem/`, compiled to `Golem` / `Golem.exe`) is the frontend companion app in the **Golem & Kiln** ecosystem, built for **SteamOS**, **Linux handhelds** (Steam Deck, Legion Go S), and **Windows** living-room/desktop setups.

## Responsibilities
- **Library & Catalog Views**: Separated, responsive cover grid navigable end-to-end with Stick / D-Pad + `A`/`B`/`L1`/`R1` and `R-Stick` scroll.
- **One-Click Port Installs & Updates**: Downloads compiled PC port builds, tracked `mods/`, metadata, and artwork from **Golem-and-Kiln** GitHub Releases or paired **Kiln** PCs.
- **Sacred Local Storage**: Keeps retail ROMs/ISOs (`ROMs/`), active saves (`Saves/`), and custom control bindings (`controls/`) separate from downloaded app/port releases (`releases/`).
- **GE-Proton Management (Linux / SteamOS)**: Manages single-slot `proton-latest` runtimes and registers `golem.desktop` / Steam Non-Steam Game shortcuts (`Add Steam Shortcut`).
- **Click-to-Bind Controls & Developer Diagnostics**: Live Xbox / PlayStation glyph remapping plus optional Developer Mode log/save bug-bundle submission back to **Kiln**.

## Build & Run
```bash
dotnet build src/Golem/Golem.csproj
dotnet run --project src/Golem/Golem.csproj
```
