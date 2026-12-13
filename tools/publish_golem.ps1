param(
    [string]$Version = "",
    [string]$Tag = "golem-v0.1.0-beta",
    [string]$BridgeTag = "golem-play-v0.1.0-beta",
    [string]$Repo = "",
    [string]$Notes = "",
    [switch]$Upload
)

$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $PSScriptRoot
$Csproj = Join-Path $Root "src\Golem\Golem.csproj"
if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$csprojXml = Get-Content -LiteralPath $Csproj -Raw
    $verNode = $csprojXml.Project.PropertyGroup | ForEach-Object { $_.GolemPlayVersion } | Where-Object {
        $txt = if ($_ -is [System.Xml.XmlElement]) { $_.InnerText } else { "$_" }
        $txt -and $txt.Trim() -match '^\d+\.\d+'
    } | Select-Object -First 1
    $verText = if ($verNode -is [System.Xml.XmlElement]) { $verNode.InnerText } else { "$verNode" }
    if ([string]::IsNullOrWhiteSpace($verText)) {
        throw "Could not read <GolemPlayVersion> from '$Csproj'."
    }
    $Version = $verText.Trim()
}
if ([string]::IsNullOrWhiteSpace($Notes)) {
    $Notes = "Golem v$Version release (rebranded companion launcher for Kiln)"
}

$LinuxAssetsDir = Join-Path $Root "src\Golem\LinuxAssets"
$IconPng = Join-Path $Root "src\Assets\golem-icon.png"
$LicenseFile = Join-Path $Root "LICENSE"
$ExportsDir = Join-Path $Root "exports"
$LinuxExportDir = Join-Path $ExportsDir "Golem-linux-x64"
$WinExportDir = Join-Path $ExportsDir "Golem-win-x64"

$LinuxAssetName = "Golem-v0.1.0-beta-linux-x64.tar.gz"
$WinAssetName = "Golem-v0.1.0-beta-win-x64.zip"
$BridgeLinuxAssetName = "GolemPlay-v0.1.0-beta-linux-x64.tar.gz"
$BridgeWinAssetName = "GolemPlay-v0.1.0-beta-win-x64.zip"

$LinuxTarPath = Join-Path $ExportsDir $LinuxAssetName
$WinZipPath = Join-Path $ExportsDir $WinAssetName
$BridgeLinuxTarPath = Join-Path $ExportsDir $BridgeLinuxAssetName
$BridgeWinZipPath = Join-Path $ExportsDir $BridgeWinAssetName

$ManifestPath = Join-Path $ExportsDir "golem-manifest.json"
$BridgeManifestPath = Join-Path $ExportsDir "golem-play-manifest.json"
$CurlInstallerPath = Join-Path $ExportsDir "install-steamdeck.sh"

$env:DOTNET_ROOT = "R:\.application\Antigravity\Data\.dotnet"
$DotnetExe = Join-Path $env:DOTNET_ROOT "dotnet.exe"
if (-not (Test-Path -LiteralPath $DotnetExe)) {
    $DotnetExe = (Get-Command dotnet).Source
}
$PythonExe = (Get-Command python).Source

$utcNow = (Get-Date).ToUniversalTime()
$BuildId = $utcNow.ToString("yyyyMMdd-HHmmss")
$BuildUtc = $utcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")

New-Item -ItemType Directory -Force -Path $ExportsDir | Out-Null

function ConvertTo-UnixLf([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return }
    $raw = [System.IO.File]::ReadAllText($Path, [System.Text.UTF8Encoding]::new($false))
    $lf = $raw.Replace("`r`n", "`n").Replace("`r", "`n")
    [System.IO.File]::WriteAllText($Path, $lf, [System.Text.UTF8Encoding]::new($false))
}

Write-Host "=== 1. Publishing Golem v$Version ($BuildId) linux-x64 ==="
if (Test-Path -LiteralPath $LinuxExportDir) {
    Remove-Item -LiteralPath $LinuxExportDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $LinuxExportDir | Out-Null

& $DotnetExe publish $Csproj -c Release -r linux-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    "-p:GolemPlayVersion=$Version" "-p:GolemPlayBuildId=$BuildId" `
    -o $LinuxExportDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish linux-x64 failed with exit code $LASTEXITCODE" }

foreach ($asset in @("install_golem.sh", "launch_golem.sh", "setup_wired_link.sh", "Install Golem.desktop", "STEAMOS_QUICKSTART.md")) {
    Copy-Item -LiteralPath (Join-Path $LinuxAssetsDir $asset) -Destination (Join-Path $LinuxExportDir $asset) -Force
}

# Seamless upgrade shims so v0.1.53 Golem Play updaters verify and transition cleanly into Golem
[System.IO.File]::WriteAllText((Join-Path $LinuxExportDir "Golem.Play"), "#!/usr/bin/env bash`nDIR=`"`$(cd `"`$(dirname `"`${BASH_SOURCE[0]}`")`" && pwd)`"`nexec `"`$DIR/Golem`" `"`$@`"`n", [System.Text.UTF8Encoding]::new($false))
[System.IO.File]::WriteAllText((Join-Path $LinuxExportDir "launch_golem_play.sh"), "#!/usr/bin/env bash`nDIR=`"`$(cd `"`$(dirname `"`${BASH_SOURCE[0]}`")`" && pwd)`"`nexec `"`$DIR/launch_golem.sh`" `"`$@`"`n", [System.Text.UTF8Encoding]::new($false))
[System.IO.File]::WriteAllText((Join-Path $LinuxExportDir "install_golem_play.sh"), "#!/usr/bin/env bash`nDIR=`"`$(cd `"`$(dirname `"`${BASH_SOURCE[0]}`")`" && pwd)`"`nexec `"`$DIR/install_golem.sh`" `"`$@`"`n", [System.Text.UTF8Encoding]::new($false))

if (Test-Path -LiteralPath $IconPng) {
    Copy-Item -LiteralPath $IconPng -Destination (Join-Path $LinuxExportDir "golem.png") -Force
    Copy-Item -LiteralPath $IconPng -Destination (Join-Path $LinuxExportDir "golem-play.png") -Force
}
if (Test-Path -LiteralPath $LicenseFile) {
    Copy-Item -LiteralPath $LicenseFile -Destination (Join-Path $LinuxExportDir "LICENSE") -Force
}

$buildInfoObj = [ordered]@{
    buildId  = $BuildId
    version  = $Version
    tag      = $Tag
    buildUtc = $BuildUtc
}
$buildInfoJson = $buildInfoObj | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText((Join-Path $LinuxExportDir "build_info.json"), $buildInfoJson.Replace("`r`n", "`n") + "`n", [System.Text.UTF8Encoding]::new($false))

Get-ChildItem -LiteralPath $LinuxExportDir -File | Where-Object {
    $_.Extension -in @(".sh", ".desktop", ".md", ".json") -or $_.Name -in @("LICENSE", "Golem.Play")
} | ForEach-Object { ConvertTo-UnixLf $_.FullName }

Copy-Item -LiteralPath (Join-Path $LinuxAssetsDir "install-steamdeck.sh") -Destination $CurlInstallerPath -Force
ConvertTo-UnixLf $CurlInstallerPath

Write-Host "Packing $LinuxTarPath with Unix 0755 permissions..."
$packPy = @"
import os, tarfile
src = r'''$LinuxExportDir'''
out_tar = r'''$LinuxTarPath'''
if os.path.exists(out_tar):
    os.remove(out_tar)
with tarfile.open(out_tar, 'w:gz', compresslevel=9) as tf:
    for root, dirs, files in os.walk(src):
        dirs.sort()
        files.sort()
        for name in files:
            full = os.path.join(root, name)
            rel = os.path.relpath(full, src).replace('\\\\', '/')
            ti = tf.gettarinfo(full, arcname=rel)
            ti.uid = 0
            ti.gid = 0
            ti.uname = ''
            ti.gname = ''
            if name in ('Golem', 'Golem.Play') or name.endswith('.sh') or name.endswith('.desktop'):
                ti.mode = 0o755
            else:
                ti.mode = 0o644
            with open(full, 'rb') as f:
                tf.addfile(ti, f)
"@
$packPy | & $PythonExe -
if ($LASTEXITCODE -ne 0) { throw "Python tar pack failed with exit code $LASTEXITCODE" }

Copy-Item -LiteralPath $LinuxTarPath -Destination $BridgeLinuxTarPath -Force

Write-Host "=== 2. Publishing Golem v$Version ($BuildId) win-x64 ==="
$WinStageDir = Join-Path $env:TEMP "golem_win_stage_$BuildId"
if (Test-Path -LiteralPath $WinStageDir) {
    Remove-Item -LiteralPath $WinStageDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $WinStageDir | Out-Null

& $DotnetExe publish $Csproj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    "-p:GolemPlayVersion=$Version" "-p:GolemPlayBuildId=$BuildId" `
    -o $WinStageDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish win-x64 failed with exit code $LASTEXITCODE" }

if (Test-Path -LiteralPath $LicenseFile) {
    Copy-Item -LiteralPath $LicenseFile -Destination (Join-Path $WinStageDir "LICENSE") -Force
}
$winReadmeText = @"
Golem (Windows x64)
===================

Quickstart (Windows)
1. Extract this folder anywhere (e.g., C:\Games\Golem\).
2. Run Golem.exe (self-contained — no extra .NET install required).
3. Open Settings -> General -> Open ROMs Folder to drop your retail ROMs/ISOs directly into GolemData\ROMs\.
   Golem appraises them read-only (nothing is dumped or extracted) and pairs them automatically with Catalog projects.
4. Or link to Kiln wirelessly/wired under Catalog -> Link / Settings -> Developer.
"@
[System.IO.File]::WriteAllText((Join-Path $WinStageDir "README.txt"), $winReadmeText, [System.Text.UTF8Encoding]::new($false))
[System.IO.File]::WriteAllText((Join-Path $WinStageDir "build_info.json"), $buildInfoJson.Replace("`r`n", "`n") + "`n", [System.Text.UTF8Encoding]::new($false))

New-Item -ItemType Directory -Force -Path $WinExportDir | Out-Null
Get-ChildItem -LiteralPath $WinExportDir -Force | Where-Object { $_.Name -notin @("GolemData", "GolemPlayData") } | Remove-Item -Recurse -Force
Get-ChildItem -LiteralPath $WinStageDir -Force | Copy-Item -Destination $WinExportDir -Recurse -Force

if (Test-Path -LiteralPath $WinZipPath) {
    Remove-Item -LiteralPath $WinZipPath -Force
}
Compress-Archive -Path (Join-Path $WinStageDir "*") -DestinationPath $WinZipPath -CompressionLevel Optimal

# Bridge Win zip contains Golem.Play.exe alongside Golem.exe so legacy v0.1.53 Windows updaters verify cleanly
$WinBridgeStageDir = Join-Path $env:TEMP "golem_win_bridge_stage_$BuildId"
if (Test-Path -LiteralPath $WinBridgeStageDir) {
    Remove-Item -LiteralPath $WinBridgeStageDir -Recurse -Force
}
Copy-Item -LiteralPath $WinStageDir -Destination $WinBridgeStageDir -Recurse -Force
Copy-Item -LiteralPath (Join-Path $WinBridgeStageDir "Golem.exe") -Destination (Join-Path $WinBridgeStageDir "Golem.Play.exe") -Force
if (Test-Path -LiteralPath $BridgeWinZipPath) {
    Remove-Item -LiteralPath $BridgeWinZipPath -Force
}
Compress-Archive -Path (Join-Path $WinBridgeStageDir "*") -DestinationPath $BridgeWinZipPath -CompressionLevel Optimal

Remove-Item -LiteralPath $WinStageDir -Recurse -Force
Remove-Item -LiteralPath $WinBridgeStageDir -Recurse -Force

$linuxSha = (Get-FileHash -LiteralPath $LinuxTarPath -Algorithm SHA256).Hash.ToLowerInvariant()
$linuxSize = (Get-Item -LiteralPath $LinuxTarPath).Length
$winSha = (Get-FileHash -LiteralPath $WinZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$winSize = (Get-Item -LiteralPath $WinZipPath).Length

$bridgeLinuxSha = (Get-FileHash -LiteralPath $BridgeLinuxTarPath -Algorithm SHA256).Hash.ToLowerInvariant()
$bridgeLinuxSize = (Get-Item -LiteralPath $BridgeLinuxTarPath).Length
$bridgeWinSha = (Get-FileHash -LiteralPath $BridgeWinZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$bridgeWinSize = (Get-Item -LiteralPath $BridgeWinZipPath).Length

$manifestObj = [ordered]@{
    version          = $Version
    buildId          = $BuildId
    buildUtc         = $BuildUtc
    tag              = $Tag
    linuxAssetName   = $LinuxAssetName
    linuxSha256      = $linuxSha
    linuxSizeBytes   = $linuxSize
    windowsAssetName = $WinAssetName
    windowsSha256    = $winSha
    windowsSizeBytes = $winSize
    notes            = $Notes
}
$manifestJson = ($manifestObj | ConvertTo-Json -Depth 4).Replace("`r`n", "`n") + "`n"
[System.IO.File]::WriteAllText($ManifestPath, $manifestJson, [System.Text.UTF8Encoding]::new($false))

$bridgeManifestObj = [ordered]@{
    version          = $Version
    buildId          = $BuildId
    buildUtc         = $BuildUtc
    tag              = $BridgeTag
    linuxAssetName   = $BridgeLinuxAssetName
    linuxSha256      = $bridgeLinuxSha
    linuxSizeBytes   = $bridgeLinuxSize
    windowsAssetName = $BridgeWinAssetName
    windowsSha256    = $bridgeWinSha
    windowsSizeBytes = $bridgeWinSize
    notes            = $Notes
}
$bridgeManifestJson = ($bridgeManifestObj | ConvertTo-Json -Depth 4).Replace("`r`n", "`n") + "`n"
[System.IO.File]::WriteAllText($BridgeManifestPath, $bridgeManifestJson, [System.Text.UTF8Encoding]::new($false))

Write-Host "Manifest written: $ManifestPath (and bridge $BridgeManifestPath)"
Write-Host "  Linux : $LinuxAssetName ($linuxSize bytes, sha256=$linuxSha)"
Write-Host "  Win64 : $WinAssetName ($winSize bytes, sha256=$winSha)"

if (-not $Upload) {
    Write-Host "Packaging complete (skipping upload; pass -Upload to publish to GitHub)."
    exit 0
}

$tok = [System.Environment]::GetEnvironmentVariable("GH_TOKEN", "User")
if ([string]::IsNullOrWhiteSpace($tok)) { $tok = $env:GH_TOKEN }
if ([string]::IsNullOrWhiteSpace($tok)) { $tok = [System.Environment]::GetEnvironmentVariable("GITHUB_TOKEN", "User") }
if ([string]::IsNullOrWhiteSpace($tok)) { $tok = $env:GITHUB_TOKEN }
if ([string]::IsNullOrWhiteSpace($tok)) { throw "GitHub PAT not found in GH_TOKEN or GITHUB_TOKEN." }

if ([string]::IsNullOrWhiteSpace($Repo)) {
    $hdrs = @{ Authorization = "Bearer $tok"; "User-Agent" = "GolemPublisher/1.0"; Accept = "application/vnd.github+json" }
    foreach ($candRepo in @("Golem-and-Kiln/golem", "sheeshfr-mods/golem")) {
        try {
            $null = Invoke-RestMethod -Uri "https://api.github.com/repos/$candRepo" -Headers $hdrs -ErrorAction Stop
            $Repo = $candRepo
            break
        } catch {
        }
    }
    if ([string]::IsNullOrWhiteSpace($Repo)) {
        throw "Could not resolve live GitHub repository (checked Golem-and-Kiln/golem and sheeshfr-mods/golem)."
    }
}

Write-Host "=== 3. Uploading assets to GitHub Release $Repo @ $Tag (and bridge $BridgeTag) ==="

$uploadPy = @'
import http.client, json, os, sys, urllib.error, urllib.parse, urllib.request

repo = sys.argv[1]
tag = sys.argv[2]
version = sys.argv[3]
notes = sys.argv[4]
files = sys.argv[5:]
tok = os.environ["GOLEM_GH_UPLOAD_TOKEN"]

headers = {
    "Authorization": f"Bearer {tok}",
    "Accept": "application/vnd.github+json",
    "User-Agent": "GolemPublisher/1.0",
}

def get_or_create_release(target_repo, target_tag):
    url = f"https://api.github.com/repos/{target_repo}/releases/tags/{urllib.parse.quote(target_tag)}"
    try:
        req = urllib.request.Request(url, headers=headers)
        with urllib.request.urlopen(req, timeout=30) as resp:
            return json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        if e.code != 404:
            raise
        payload = json.dumps({
            "tag_name": target_tag,
            "name": f"Golem v{version}",
            "body": notes,
            "prerelease": True,
        }).encode("utf-8")
        creq = urllib.request.Request(
            f"https://api.github.com/repos/{target_repo}/releases",
            data=payload,
            headers={**headers, "Content-Type": "application/json"},
            method="POST",
        )
        with urllib.request.urlopen(creq, timeout=30) as resp:
            return json.loads(resp.read().decode("utf-8"))

rel = get_or_create_release(repo, tag)
rel_id = rel["id"]
target_names = {os.path.basename(p) for p in files}

for asset in rel.get("assets", []):
    if asset["name"] in target_names:
        del_req = urllib.request.Request(f"https://api.github.com/repos/{repo}/releases/assets/{asset['id']}", headers=headers, method="DELETE")
        with urllib.request.urlopen(del_req, timeout=30) as _:
            pass
        print(f"[{tag}] Deleted old asset: {asset['name']}")

for path in files:
    name = os.path.basename(path)
    size = os.path.getsize(path)
    ctype = "application/json" if name.endswith(".json") else (
        "text/x-shellscript" if name.endswith(".sh") else (
            "application/gzip" if name.endswith(".tar.gz") else "application/zip"
        )
    )
    upload_path = f"/repos/{repo}/releases/{rel_id}/assets?name={urllib.parse.quote(name)}"
    conn = http.client.HTTPSConnection("uploads.github.com", timeout=300)
    with open(path, "rb") as fp:
        data = fp.read()
    up_headers = dict(headers)
    up_headers["Content-Type"] = ctype
    up_headers["Content-Length"] = str(size)
    conn.request("POST", upload_path, body=data, headers=up_headers)
    up_resp = conn.getresponse()
    body = up_resp.read().decode("utf-8", errors="replace")
    conn.close()
    if up_resp.status not in (200, 201):
        raise RuntimeError(f"[{tag}] Failed uploading {name}: HTTP {up_resp.status} {body}")
    print(f"[{tag}] Uploaded asset: {name} ({size} bytes)")

release_body = (
    f"### Golem v{version}\n\n"
    f"{notes}\n\n"
    "#### Steam Deck / Linux Quick Install (One-Line Konsole)\n"
    "```bash\n"
    f"curl -fsSL https://github.com/{repo}/releases/download/{tag}/install-steamdeck.sh | bash\n"
    "```\n\n"
    "Or download `" + os.path.basename(files[0]) + "`, extract anywhere, and double-click **`Install Golem.desktop`** (no terminal needed).\n\n"
    "Then open **Steam -> Games -> Add a Non-Steam Game... -> Golem**, return to Gaming Mode, open **Settings -> General -> Open ROMs Folder**, and drop your retail ROMs/ISOs inside."
)
patch_payload = json.dumps({"name": f"Golem v{version}", "body": release_body}).encode("utf-8")
patch_req = urllib.request.Request(
    f"https://api.github.com/repos/{repo}/releases/{rel_id}",
    data=patch_payload,
    headers={**headers, "Content-Type": "application/json"},
    method="PATCH",
)
with urllib.request.urlopen(patch_req, timeout=30) as resp:
    if resp.status not in (200, 201):
        raise RuntimeError(f"[{tag}] Failed patching release body: HTTP {resp.status}")
print(f"[{tag}] Updated release notes for v{version}.")
'@

$env:GOLEM_GH_UPLOAD_TOKEN = $tok
try {
    $uploadPy | & $PythonExe - $Repo $Tag $Version $Notes $LinuxTarPath $WinZipPath $ManifestPath $CurlInstallerPath
    if ($LASTEXITCODE -ne 0) { throw "Primary GitHub upload failed with exit code $LASTEXITCODE" }

    if (-not [string]::IsNullOrWhiteSpace($BridgeTag) -and $BridgeTag -ne $Tag) {
        $uploadPy | & $PythonExe - $Repo $BridgeTag $Version $Notes $BridgeLinuxTarPath $BridgeWinZipPath $BridgeManifestPath $CurlInstallerPath
        if ($LASTEXITCODE -ne 0) { throw "Bridge GitHub upload failed with exit code $LASTEXITCODE" }
    }
}
finally {
    Remove-Item Env:GOLEM_GH_UPLOAD_TOKEN -ErrorAction SilentlyContinue
}
