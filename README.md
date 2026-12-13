<div align="center">
  <img src="src/Assets/kiln-logo.png" alt="Kiln Logo" width="128" />
  <h1>Kiln</h1>
  <p>A local-first desktop engineering workbench for multi-platform semantic C99 decompilation, native Windows PC ports, mods, and game preservation — half of the <a href="https://github.com/Golem-and-Kiln"><b>Golem &amp; Kiln</b></a> ecosystem.</p>
  <p>Vibe coded by <a href="https://github.com/sheeshfr"><b>SheeshFr</b></a></p>
</div>

---

## One Ecosystem, Two Apps

**Golem & Kiln** separates **making** clean-room decomps & PC ports (**Kiln**) from **playing** them on your handheld or living-room PC (**Golem**), connected over `Golem.Sync`:

<table>
  <tr>
    <th align="center" width="50%">
      <img src="src/Assets/kiln-logo.png" alt="Kiln" width="112" /><br/>
      Kiln (<code>src/Kiln/</code> · <a href="https://github.com/Golem-and-Kiln/kiln">Golem-and-Kiln/kiln</a>)
    </th>
    <th align="center" width="50%">
      <img src="src/Assets/golem-logo.png" alt="Golem" width="112" /><br/>
      Golem (<code>src/Golem/</code> · <a href="https://github.com/Golem-and-Kiln/golem">Golem-and-Kiln/golem</a>)
    </th>
  </tr>
  <tr>
    <td valign="top">
      <b>Role:</b> Desktop studio &amp; build host (Windows)<br/>
      <b>Does:</b>
      <ul>
        <li>Tracks semantic C99 decompilation across N64, PS1, PS2, and Win32 PC against read-only truth oracles</li>
        <li>Builds &amp; smoke-tests native PC ports and siloed A→Z <code>mods/</code></li>
        <li>Manages toolchains (Ghidra, LLVM-MinGW, N64Recomp/RT64, PsyCross, PS2Recomp)</li>
        <li>Unifies clean-room decomp + PC port source into <code>Published/&lt;game&gt;-golem/</code></li>
        <li>Hosts release zips, artwork, saves, and pairing over <code>Golem.Sync</code></li>
      </ul>
    </td>
    <td valign="top">
      <b>Role:</b> Handheld &amp; living-room companion launcher (SteamOS / Linux &amp; Windows)<br/>
      <b>Does:</b>
      <ul>
        <li>Presents controller-first <b>Library</b> and <b>Catalog</b> views scaled for Steam Deck &amp; Legion Go S</li>
        <li>Installs &amp; updates PC port builds, mods, and artwork from GitHub Releases or Kiln</li>
        <li>Manages GE-Proton runtimes &amp; Steam Non-Steam shortcuts on Linux / SteamOS</li>
        <li>Keeps retail <code>ROMs/</code>, <code>Saves/</code>, and click-to-bind <code>controls/</code> safe across updates</li>
        <li>Pushes Developer Mode logs &amp; bug bundles back to Kiln</li>
      </ul>
    </td>
  </tr>
</table>

> Both apps communicate via **[`src/Golem.Sync/`](src/Golem.Sync/)**, a shared cross-platform .NET library containing the wire DTOs, LAN/link-local discovery, Kestrel HTTP server/client, and handheld storage manager. The standalone player-only repo lives at **[`Golem-and-Kiln/golem`](https://github.com/Golem-and-Kiln/golem)**.

---

## Features

- **Multi-Platform Semantic Decompilation (`semantic/<Game>/`):** End-to-end workspace tracking and verification across **Nintendo 64**, **PlayStation 1**, **PlayStation 2**, and **Win32 PC** targets, enforcing clean, typed, human-readable C99 grounded against read-only truth oracles (`recomp/`).
- **Native Windows PC Ports & Mods (`pc port/<Game>/`):** Dedicated port orchestration with codebase wiring progress, automated boilerplate/stub auditing, tracked `mods/` bundles, and live smoke-test workflows.
- **Unified Git Publishing (`Published/<game>-golem/`):** Stages clean-room semantic decompilation (`decomp/`) and clean-room PC port source & mods (`pc-port/`) together inside a single local directory per game and tracks published status on Home cards and Game Detail views.
- **Built-In Toolchain Manager:** One-click download, version checking, and external tool linking for **Ghidra**, **LLVM-MinGW**, **N64Recomp / RT64**, **PsyCross**, **PS2Recomp**, **CMake / Ninja**, and bundled Python analysis pipelines.
- **Agent-First Design:** Live machine-readable state (`golem_context.json`), task-scoped agent documentation (`FOR_AGENTS.md` + `agent_docs/`), CLI automation hooks (`--status-json`, `--export-decomp`, `--focus`), and one-click autonomous mission prompt builders.
- **100% Local-First & Private:** Zero telemetry or tracking. Retail ROMs, disc images, and derived local databases stay strictly on your own hardware.

---

## Repository Structure

- **[`Kiln.sln`](Kiln.sln)**: Root .NET 8 solution uniting all three projects (`Kiln`, `Golem`, `Golem.Sync`).
- **[`src/Kiln/`](src/Kiln/)**: Desktop workbench (**Kiln**, C# / .NET 8 / Avalonia 11.2.4) — UI views, platform providers, toolchain manager, port auditor, clean-room export sanitizer, and `PublishedWorkspaceService`. See [`src/Kiln/README.md`](src/Kiln/README.md).
- **[`src/Golem/`](src/Golem/)**: Handheld/living-room companion launcher (**Golem**) for SteamOS/Linux & Windows (mirrored standalone to [`Golem-and-Kiln/golem`](https://github.com/Golem-and-Kiln/golem)). See [`src/Golem/README.md`](src/Golem/README.md).
- **[`src/Golem.Sync/`](src/Golem.Sync/)**: Shared protocol, discovery, HTTP sync, and handheld storage library. See [`src/Golem.Sync/README.md`](src/Golem.Sync/README.md).
- **[`src/Assets/`](src/Assets/)**: Shared app icons and mascots (`kiln-logo.png`, `kiln-icon.png`, `kiln.ico`, `golem-logo.png`, `golem-icon.png`, `golem.ico`).
- **[`agent_docs/`](agent_docs/)**: Modular AI workflow guides (`SEMANTIC_WORKFLOW.md`, `PC_PORT_WORKFLOW.md`, `TOOLCHAIN_REFERENCE.md`, `CLI_AND_SYNC.md`) and Dewey-Decimal PS1/PC engine codex references under `extras/`.
- **[`toolchain/bundled/`](toolchain/bundled/)**: Bundled Python semantic verification, intake, and macro-decompilation scripts plus `ps2-chd` C wrapper sources.
- **[`AGENTS.md`](AGENTS.md) & [`FOR_AGENTS.md`](FOR_AGENTS.md)**: Hard workspace boundaries, anti-cheat semantic decompilation rules, and agent routing table.
- **[`vault/legal_warning.txt`](vault/legal_warning.txt)**: Local-only knowledge vault isolation notice.

---

## Building from Source

### Prerequisites
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

### Build Everything
```bash
dotnet build Kiln.sln -c Release
```

### Run Kiln (Desktop Workbench)
```bash
dotnet run --project src/Kiln/Kiln.csproj
```

### Run Golem (Handheld / Companion Launcher)
```bash
dotnet run --project src/Golem/Golem.csproj
```

> **Note:** Local working directories (`roms/`, `semantic/`, `pc port/`, `reference_library/`, `Published/`, `exports/`, `vault/`, downloaded `toolchain/` binaries, and `golem_*.json` state files) are intentionally excluded via `.gitignore` and managed locally by Kiln at runtime.

---

## Legal & Clean-Room Notice

No retail ROMs, disc images (`.iso`, `.chd`, `.bin`, `.cue`, `.z64`, `.v64`, `.n64`), copyrighted game assets, executable binaries, or user-derived local `vault/` databases are included in this repository. **Golem & Kiln** are clean-room software tools; users must supply their own lawfully owned game media locally.

---

## License

This project is licensed under the [GNU General Public License v3.0](LICENSE).
