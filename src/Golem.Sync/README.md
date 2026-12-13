# Golem.Sync

Shared cross-platform protocol, DTO, LAN discovery, HTTP sync client/server, and handheld storage library shared between **Kiln** (`src/Kiln`) and **Golem** (`src/Golem`).

## Key Components
- **`SyncModels.cs`**: Wire DTOs (`PeerAnnouncement`, `CatalogGameItem`, `ReleaseManifest`, `PlayUpdateManifest`, `SaveSyncRequest`, `BugReportManifest`, `ControlBindingEntry`).
- **`LanDiscoveryService.cs`**: UDP multicast/broadcast peer discovery (`224.0.0.167:53317`) plus link-local/neighbor detection.
- **`GolemSyncServer.cs` & `GolemSyncClient.cs`**: Kestrel-based HTTP endpoints and typed client for catalog sync, release zip streaming, artwork, save revision transfers, and pairing.
- **`HandheldStorageManager.cs`**: Local handheld vault layout (`ROMs/`, `Saves/`, `controls/`, `releases/`, `play_settings.json`).
