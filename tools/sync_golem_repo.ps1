param(
    [string]$Org = "",
    [string]$RepoName = "golem",
    [switch]$Push
)

$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $PSScriptRoot
$GitExe = "R:\.application\Antigravity\Data\AppData\Local\Programs\Git\cmd\git.exe"
if (-not (Test-Path -LiteralPath $GitExe)) {
    $GitExe = (Get-Command git).Source
}
$DotnetExe = "R:\.application\Antigravity\Data\.dotnet\dotnet.exe"
if (-not (Test-Path -LiteralPath $DotnetExe)) {
    $DotnetExe = (Get-Command dotnet).Source
}

$tok = [System.Environment]::GetEnvironmentVariable("GH_TOKEN", "User")
if ([string]::IsNullOrWhiteSpace($tok)) { $tok = $env:GH_TOKEN }
if ([string]::IsNullOrWhiteSpace($tok)) { $tok = [System.Environment]::GetEnvironmentVariable("GITHUB_TOKEN", "User") }
if ([string]::IsNullOrWhiteSpace($tok)) { $tok = $env:GITHUB_TOKEN }

if ([string]::IsNullOrWhiteSpace($Org)) {
    $hdrs = @{ "User-Agent" = "GolemSyncRepo/1.0"; Accept = "application/vnd.github+json" }
    if (-not [string]::IsNullOrWhiteSpace($tok)) {
        $hdrs["Authorization"] = "Bearer $tok"
    }
    foreach ($candOrg in @("Golem-and-Kiln", "sheeshfr-mods")) {
        try {
            $null = Invoke-RestMethod -Uri "https://api.github.com/repos/$candOrg/$RepoName" -Headers $hdrs -ErrorAction Stop
            $Org = $candOrg
            break
        } catch {
        }
    }
    if ([string]::IsNullOrWhiteSpace($Org)) {
        throw "Could not find remote repo golem under Golem-and-Kiln or sheeshfr-mods."
    }
}

$RemoteUrl = "https://github.com/$Org/$RepoName.git"
$StageDir = Join-Path $env:TEMP "golem_frontend_repo_stage"
if (Test-Path -LiteralPath $StageDir) {
    Remove-Item -LiteralPath $StageDir -Recurse -Force
}

Write-Host "=== 1. Cloning $RemoteUrl into clean stage ==="
& $GitExe clone $RemoteUrl $StageDir
if ($LASTEXITCODE -ne 0) { throw "git clone $RemoteUrl failed" }

$Branch = (& $GitExe -C $StageDir rev-parse --abbrev-ref HEAD).Trim()
if ([string]::IsNullOrWhiteSpace($Branch)) { $Branch = "main" }

Write-Host "=== 2. Clearing non-frontend files from working tree (preserving .git history) ==="
Get-ChildItem -LiteralPath $StageDir -Force | Where-Object { $_.Name -ne ".git" } | Remove-Item -Recurse -Force

Write-Host "=== 3. Copying standalone Golem frontend sources ==="
New-Item -ItemType Directory -Force -Path (Join-Path $StageDir "src\Assets") | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $StageDir "data") | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $StageDir "tools") | Out-Null

Copy-Item -LiteralPath (Join-Path $Root "LICENSE") -Destination (Join-Path $StageDir "LICENSE") -Force

$golemGitignore = @"
# Build & local runtime data
src/Golem/bin/
src/Golem/obj/
src/Golem.Sync/bin/
src/Golem.Sync/obj/
exports/
GolemData/
GolemPlayData/
userdata/
**/__pycache__/
*.pyc
"@
[System.IO.File]::WriteAllText((Join-Path $StageDir ".gitignore"), $golemGitignore.Replace("`r`n", "`n"), [System.Text.UTF8Encoding]::new($false))

$golemSln = @"

Microsoft Visual Studio Solution File, Format Version 12.00
# Visual Studio Version 17
VisualStudioVersion = 17.0.31903.59
MinimumVisualStudioVersion = 10.0.40219.1
Project("{2150E333-8FDC-42A3-9474-1A3956D46DE8}") = "src", "src", "{F107C411-FEC5-4548-9213-025F30D98218}"
EndProject
Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Golem", "src\Golem\Golem.csproj", "{D19DA6DA-1661-4B2A-B8FF-34CDB7C89A6D}"
EndProject
Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Golem.Sync", "src\Golem.Sync\Golem.Sync.csproj", "{3E4780F9-7864-40E5-A225-E05878BDB917}"
EndProject
Global
	GlobalSection(SolutionConfigurationPlatforms) = preSolution
		Debug|Any CPU = Debug|Any CPU
		Release|Any CPU = Release|Any CPU
	EndGlobalSection
	GlobalSection(ProjectConfigurationPlatforms) = postSolution
		{D19DA6DA-1661-4B2A-B8FF-34CDB7C89A6D}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
		{D19DA6DA-1661-4B2A-B8FF-34CDB7C89A6D}.Debug|Any CPU.Build.0 = Debug|Any CPU
		{D19DA6DA-1661-4B2A-B8FF-34CDB7C89A6D}.Release|Any CPU.ActiveCfg = Release|Any CPU
		{D19DA6DA-1661-4B2A-B8FF-34CDB7C89A6D}.Release|Any CPU.Build.0 = Release|Any CPU
		{3E4780F9-7864-40E5-A225-E05878BDB917}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
		{3E4780F9-7864-40E5-A225-E05878BDB917}.Debug|Any CPU.Build.0 = Debug|Any CPU
		{3E4780F9-7864-40E5-A225-E05878BDB917}.Release|Any CPU.ActiveCfg = Release|Any CPU
		{3E4780F9-7864-40E5-A225-E05878BDB917}.Release|Any CPU.Build.0 = Release|Any CPU
	EndGlobalSection
	GlobalSection(NestedProjects) = preSolution
		{D19DA6DA-1661-4B2A-B8FF-34CDB7C89A6D} = {F107C411-FEC5-4548-9213-025F30D98218}
		{3E4780F9-7864-40E5-A225-E05878BDB917} = {F107C411-FEC5-4548-9213-025F30D98218}
	EndGlobalSection
EndGlobal
"@
[System.IO.File]::WriteAllText((Join-Path $StageDir "Golem.sln"), $golemSln.Replace("`r`n", "`n"), [System.Text.UTF8Encoding]::new($false))

$playerReadme = @"
<div align="center">
  <img src="src/Assets/golem-logo.png" alt="Golem Logo" width="128" />
  <h1>Golem</h1>
  <p>Controller-first handheld and living-room launcher for <a href="https://github.com/Golem-and-Kiln/kiln"><b>Kiln</b></a> native PC ports across N64, PlayStation 1, PlayStation 2, and Win32 PC titles.</p>
  <p>Vibe coded by <a href="https://github.com/sheeshfr"><b>SheeshFr</b></a></p>
</div>

---

## SteamOS / Steam Deck / Linux Handheld Quickstart

Open **Konsole** in Desktop Mode and run:

````bash
curl -fsSL https://github.com/Golem-and-Kiln/golem/releases/download/golem-v0.1.0-beta/install-steamdeck.sh | bash
````

Or download the latest archive from **[Releases](https://github.com/Golem-and-Kiln/golem/releases)**, extract anywhere, and double-click **`Install Golem.desktop`**.

### Key Features
- **Gamepad-First Library & Catalog:** Scaled cleanly for Steam Deck (`800p`) and Legion Go S (`1200p`), navigable 100% with Stick/D-Pad (`A`/`B`, `R-Stick` scroll, `L1`/`R1` tab toggle).
- **Direct Public Catalog + Read-Only ROM Pairing:** Drop your lawfully owned ROMs/ISOs into `ROMs/` (`~/Golem/ROMs/` or `~/GolemPlay/ROMs/`). Golem appraises them strictly read-only without dumping or modifying files.
- **Built-In GE-Proton & Steam Shortcuts:** One-click **Add Steam Shortcut** for Gaming Mode + automatic single-slot **`proton-latest`** updates.
- **Developer Mode (Kiln Sync):** Optional wireless PIN pairing or wired USB-to-Ethernet sync with **[Kiln](https://github.com/Golem-and-Kiln/kiln)** for active decompilation & port testing.

---

## Building from Source

````bash
dotnet build Golem.sln -c Release
dotnet run --project src/Golem/Golem.csproj -c Release
````

---

## Repository Contents

- **[`src/Golem/`](src/Golem/)**: Avalonia 11.2.4 handheld & desktop frontend launcher (`Golem` / `Golem.exe`).
- **[`src/Golem.Sync/`](src/Golem.Sync/)**: Shared protocol, LAN/wired discovery, Kestrel sync server/client, and handheld storage manager.
- **[`data/game_metadata_catalog.json`](data/game_metadata_catalog.json)**: Curated game metadata catalog (no copyrighted artwork or retail ROMs).
- **[`tools/publish_golem.ps1`](tools/publish_golem.ps1)**: Cross-platform release bundler for Linux x64 and Windows x64.

---

## Legal & Clean-Room Notice

No retail ROMs, disc images, copyrighted game artwork, or compiled binaries escape local storage. Golem is a clean-room launcher; players supply their own lawfully owned copies locally.

## License

This project is licensed under the [GNU General Public License v3.0](LICENSE).
"@
[System.IO.File]::WriteAllText((Join-Path $StageDir "README.md"), $playerReadme.Replace("`r`n", "`n"), [System.Text.UTF8Encoding]::new($false))

function Copy-FilteredTree([string]$Src, [string]$Dst) {
    New-Item -ItemType Directory -Force -Path $Dst | Out-Null
    Get-ChildItem -LiteralPath $Src -Force | ForEach-Object {
        if ($_.PSIsContainer) {
            if ($_.Name -in @("bin", "obj", ".vs", "__pycache__")) { return }
            Copy-FilteredTree $_.FullName (Join-Path $Dst $_.Name)
        } else {
            Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $Dst $_.Name) -Force
        }
    }
}

Copy-FilteredTree (Join-Path $Root "src\Golem") (Join-Path $StageDir "src\Golem")
Copy-FilteredTree (Join-Path $Root "src\Golem.Sync") (Join-Path $StageDir "src\Golem.Sync")

foreach ($asset in @("golem-logo.png", "golem-icon.png", "golem.ico")) {
    Copy-Item -LiteralPath (Join-Path $Root "src\Assets\$asset") -Destination (Join-Path $StageDir "src\Assets\$asset") -Force
}
Copy-Item -LiteralPath (Join-Path $Root "data\game_metadata_catalog.json") -Destination (Join-Path $StageDir "data\game_metadata_catalog.json") -Force
Copy-Item -LiteralPath (Join-Path $Root "tools\publish_golem.ps1") -Destination (Join-Path $StageDir "tools\publish_golem.ps1") -Force

Write-Host "=== 4. Verifying standalone dotnet build in staged Golem repo ==="
$env:DOTNET_ROOT = Split-Path -Parent $DotnetExe
& $DotnetExe build (Join-Path $StageDir "Golem.sln") -c Release
if ($LASTEXITCODE -ne 0) { throw "Standalone Golem.sln build failed in $StageDir" }

# Clean bin/obj produced by build verification before staging git commit
foreach ($cleanDir in @("src\Golem\bin", "src\Golem\obj", "src\Golem.Sync\bin", "src\Golem.Sync\obj")) {
    $p = Join-Path $StageDir $cleanDir
    if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Recurse -Force }
}

& $GitExe -C $StageDir add -A
$status = & $GitExe -C $StageDir status --short
if (-not $status) {
    Write-Host "No changes to commit in $Org/$RepoName."
    exit 0
}

& $GitExe -C $StageDir commit -m "Rebrand to Golem standalone frontend (Golem & Kiln ecosystem)"
if ($LASTEXITCODE -ne 0) { throw "git commit in staged golem repo failed" }

if ($Push) {
    Write-Host "=== 5. Pushing standalone Golem repo to $RemoteUrl ($Branch) ==="
    & $GitExe -C $StageDir push origin $Branch
    if ($LASTEXITCODE -ne 0) { throw "git push $RemoteUrl failed" }
    Write-Host "Standalone Golem repo pushed cleanly to $RemoteUrl!"
} else {
    Write-Host "Staged and verified cleanly at $StageDir (pass -Push to push to GitHub)."
}
