param(
    [string]$Version = "",
    [string]$Tag = "golem-play-v0.1.0-beta",
    [string]$Repo = "sheeshfr-mods/golem",
    [string]$Notes = "",
    [switch]$Upload
)

$ErrorActionPreference = "Stop"

$Root = "R:\Golem"
$Csproj = Join-Path $Root "src\Golem.Play\Golem.Play.csproj"
if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$csprojXml = Get-Content -LiteralPath $Csproj -Raw
    $verNode = $csprojXml.Project.PropertyGroup | ForEach-Object { $_.GolemPlayVersion } | Where-Object { $_ } | Select-Object -First 1
    $verText = if ($verNode -is [System.Xml.XmlElement]) { $verNode.InnerText } else { "$verNode" }
    if ([string]::IsNullOrWhiteSpace($verText)) {
        throw "Could not read <GolemPlayVersion> from '$Csproj'."
    }
    $Version = $verText.Trim()
}
if ([string]::IsNullOrWhiteSpace($Notes)) {
    $Notes = "Golem Play v$Version release"
}
$LinuxAssetsDir = Join-Path $Root "src\Golem.Play\LinuxAssets"
$IconPng = Join-Path $Root "src\Assets\golem-play-icon.png"
$LicenseFile = Join-Path $Root "LICENSE"
$ExportsDir = Join-Path $Root "exports"
$LinuxExportDir = Join-Path $ExportsDir "GolemPlay-linux-x64"
$WinExportDir = Join-Path $ExportsDir "GolemPlay-win-x64"
$WinReadmeSrc = Join-Path $WinExportDir "README.txt"

$LinuxAssetName = "GolemPlay-v0.1.0-beta-linux-x64.tar.gz"
$WinAssetName = "GolemPlay-v0.1.0-beta-win-x64.zip"
$LinuxTarPath = Join-Path $ExportsDir $LinuxAssetName
$WinZipPath = Join-Path $ExportsDir $WinAssetName
$ManifestPath = Join-Path $ExportsDir "golem-play-manifest.json"
$CurlInstallerPath = Join-Path $ExportsDir "install-steamdeck.sh"

$env:DOTNET_ROOT = "R:\.application\Antigravity\Data\.dotnet"
$DotnetExe = Join-Path $env:DOTNET_ROOT "dotnet.exe"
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

Write-Host "=== 1. Publishing Golem Play v$Version ($BuildId) linux-x64 ==="
if (Test-Path -LiteralPath $LinuxExportDir) {
    Remove-Item -LiteralPath $LinuxExportDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $LinuxExportDir | Out-Null

& $DotnetExe publish $Csproj -c Release -r linux-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    "-p:GolemPlayVersion=$Version" "-p:GolemPlayBuildId=$BuildId" `
    -o $LinuxExportDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish linux-x64 failed with exit code $LASTEXITCODE" }

foreach ($asset in @("install_golem_play.sh", "launch_golem_play.sh", "setup_wired_link.sh", "Install Golem Play.desktop", "STEAMOS_QUICKSTART.md")) {
    Copy-Item -LiteralPath (Join-Path $LinuxAssetsDir $asset) -Destination (Join-Path $LinuxExportDir $asset) -Force
}
if (Test-Path -LiteralPath $IconPng) {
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
    $_.Extension -in @(".sh", ".desktop", ".md", ".json") -or $_.Name -eq "LICENSE"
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
            if name == 'Golem.Play' or name.endswith('.sh') or name.endswith('.desktop'):
                ti.mode = 0o755
            else:
                ti.mode = 0o644
            with open(full, 'rb') as f:
                tf.addfile(ti, f)
"@
$packPy | & $PythonExe -
if ($LASTEXITCODE -ne 0) { throw "Python tar pack failed with exit code $LASTEXITCODE" }

Write-Host "=== 2. Publishing Golem Play v$Version ($BuildId) win-x64 ==="
$WinStageDir = Join-Path $env:TEMP "golem_play_win_stage_$BuildId"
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
Golem Play (Windows x64)
========================

Quickstart (Windows)
1. Extract this folder anywhere (e.g., C:\Games\GolemPlay\).
2. Run Golem.Play.exe (self-contained — no extra .NET install required).
3. Open Settings -> General -> Open ROMs Folder to drop your retail ROMs/ISOs directly into GolemPlayData\ROMs\.
   Golem Play appraises them read-only (nothing is dumped or extracted) and pairs them automatically with Catalog projects.
4. Or link to Golem Build wirelessly/wired under Catalog -> Link / Settings -> Developer.
"@
[System.IO.File]::WriteAllText((Join-Path $WinStageDir "README.txt"), $winReadmeText, [System.Text.UTF8Encoding]::new($false))
[System.IO.File]::WriteAllText((Join-Path $WinStageDir "build_info.json"), $buildInfoJson.Replace("`r`n", "`n") + "`n", [System.Text.UTF8Encoding]::new($false))

New-Item -ItemType Directory -Force -Path $WinExportDir | Out-Null
Get-ChildItem -LiteralPath $WinExportDir -Force | Where-Object { $_.Name -ne "GolemPlayData" } | Remove-Item -Recurse -Force
Get-ChildItem -LiteralPath $WinStageDir -Force | Copy-Item -Destination $WinExportDir -Recurse -Force

if (Test-Path -LiteralPath $WinZipPath) {
    Remove-Item -LiteralPath $WinZipPath -Force
}
Compress-Archive -Path (Join-Path $WinStageDir "*") -DestinationPath $WinZipPath -CompressionLevel Optimal
Remove-Item -LiteralPath $WinStageDir -Recurse -Force

$linuxSha = (Get-FileHash -LiteralPath $LinuxTarPath -Algorithm SHA256).Hash.ToLowerInvariant()
$linuxSize = (Get-Item -LiteralPath $LinuxTarPath).Length
$winSha = (Get-FileHash -LiteralPath $WinZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$winSize = (Get-Item -LiteralPath $WinZipPath).Length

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

Write-Host "Manifest written: $ManifestPath"
Write-Host "  Linux : $LinuxAssetName ($linuxSize bytes, sha256=$linuxSha)"
Write-Host "  Win64 : $WinAssetName ($winSize bytes, sha256=$winSha)"

if (-not $Upload) {
    Write-Host "Packaging complete (skipping upload; pass -Upload to publish to GitHub)."
    exit 0
}

Write-Host "=== 3. Uploading assets to GitHub Release $Repo @ $Tag ==="
$tok = [System.Environment]::GetEnvironmentVariable("GH_TOKEN", "User")
if ([string]::IsNullOrWhiteSpace($tok)) { $tok = $env:GH_TOKEN }
if ([string]::IsNullOrWhiteSpace($tok)) { $tok = [System.Environment]::GetEnvironmentVariable("GITHUB_TOKEN", "User") }
if ([string]::IsNullOrWhiteSpace($tok)) { $tok = $env:GITHUB_TOKEN }
if ([string]::IsNullOrWhiteSpace($tok)) { throw "GitHub PAT not found in GH_TOKEN or GITHUB_TOKEN." }

$uploadPy = @'
import http.client, json, os, sys, urllib.parse, urllib.request

repo = sys.argv[1]
tag = sys.argv[2]
version = sys.argv[3]
notes = sys.argv[4]
files = sys.argv[5:]
tok = os.environ["GOLEM_GH_UPLOAD_TOKEN"]

headers = {
    "Authorization": f"Bearer {tok}",
    "Accept": "application/vnd.github+json",
    "User-Agent": "GolemPlayPublisher/1.0",
}

req = urllib.request.Request(f"https://api.github.com/repos/{repo}/releases/tags/{urllib.parse.quote(tag)}", headers=headers)
with urllib.request.urlopen(req, timeout=30) as resp:
    rel = json.loads(resp.read().decode("utf-8"))

rel_id = rel["id"]
target_names = {os.path.basename(p) for p in files}

for asset in rel.get("assets", []):
    if asset["name"] in target_names:
        del_req = urllib.request.Request(f"https://api.github.com/repos/{repo}/releases/assets/{asset['id']}", headers=headers, method="DELETE")
        with urllib.request.urlopen(del_req, timeout=30) as _:
            pass
        print(f"Deleted old asset: {asset['name']}")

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
        raise RuntimeError(f"Failed uploading {name}: HTTP {up_resp.status} {body}")
    print(f"Uploaded asset: {name} ({size} bytes)")

release_body = (
    f"### Golem Play v{version}\n\n"
    f"{notes}\n\n"
    "#### Steam Deck / Linux Quick Install (One-Line Konsole)\n"
    "```bash\n"
    f"curl -fsSL https://github.com/{repo}/releases/download/{tag}/install-steamdeck.sh | bash\n"
    "```\n\n"
    "Or download `" + os.path.basename(files[0]) + "`, extract anywhere, and double-click **`Install Golem Play.desktop`** (no terminal needed).\n\n"
    "Then open **Steam → Games → Add a Non-Steam Game… → Golem Play**, return to Gaming Mode, open **Settings → General → Open ROMs Folder**, and drop your retail ROMs/ISOs inside."
)
patch_payload = json.dumps({"body": release_body}).encode("utf-8")
patch_req = urllib.request.Request(
    f"https://api.github.com/repos/{repo}/releases/{rel_id}",
    data=patch_payload,
    headers={**headers, "Content-Type": "application/json"},
    method="PATCH",
)
with urllib.request.urlopen(patch_req, timeout=30) as resp:
    if resp.status not in (200, 201):
        raise RuntimeError(f"Failed patching release body: HTTP {resp.status}")
print(f"Updated release notes for v{version}.")
'@

$env:GOLEM_GH_UPLOAD_TOKEN = $tok
try {
    $uploadPy | & $PythonExe - $Repo $Tag $Version $Notes $LinuxTarPath $WinZipPath $ManifestPath $CurlInstallerPath
    if ($LASTEXITCODE -ne 0) { throw "GitHub upload script failed with exit code $LASTEXITCODE" }
}
finally {
    Remove-Item Env:GOLEM_GH_UPLOAD_TOKEN -ErrorAction SilentlyContinue
}
