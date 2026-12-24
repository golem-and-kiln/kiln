$ErrorActionPreference = "Stop"

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$KilnRoot = Split-Path -Parent $ScriptDir
$HubRoot = Split-Path -Parent $KilnRoot
$Csproj = Join-Path $KilnRoot "src\Kiln\Kiln.csproj"
$WinOutDir = Join-Path $HubRoot "Shared\Releases\Kiln-win-x64"
$LinuxOutDir = Join-Path $HubRoot "Shared\Releases\Kiln-linux-x64"
$WinExeDest = Join-Path $KilnRoot "Kiln.exe"
$LinuxBinDest = Join-Path $KilnRoot "Kiln"

$running = Get-Process -Name "Kiln" -ErrorAction SilentlyContinue | Where-Object {
    try { $_.Path -and ([System.IO.Path]::GetFullPath($_.Path) -ieq [System.IO.Path]::GetFullPath($WinExeDest)) } catch { $false }
}
if ($running) {
    $pids = ($running | ForEach-Object { $_.Id }) -join ", "
    throw "Kiln.exe is currently running (PID: $pids). Close Kiln before running build_kiln_dual.ps1."
}

$DotnetExe = "R:\applications\Antigravity\Data\.dotnet\dotnet.exe"
if (-not (Test-Path -LiteralPath $DotnetExe)) {
    $DotnetExe = (Get-Command dotnet).Source
}

function ConvertTo-UnixLf([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return }
    $raw = [System.IO.File]::ReadAllText($Path, [System.Text.UTF8Encoding]::new($false))
    $lf = $raw.Replace("`r`n", "`n").Replace("`r", "`n")
    [System.IO.File]::WriteAllText($Path, $lf, [System.Text.UTF8Encoding]::new($false))
}

Write-Host "=== 1. Publishing Kiln win-x64 single-file binary ==="
New-Item -ItemType Directory -Force -Path $WinOutDir | Out-Null
& $DotnetExe publish $Csproj `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $WinOutDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish win-x64 failed with exit code $LASTEXITCODE" }

Copy-Item -LiteralPath (Join-Path $WinOutDir "Kiln.exe") -Destination $WinExeDest -Force
if (Test-Path -LiteralPath (Join-Path $KilnRoot "LICENSE")) {
    Copy-Item -LiteralPath (Join-Path $KilnRoot "LICENSE") -Destination (Join-Path $WinOutDir "LICENSE") -Force
}
if (Test-Path -LiteralPath (Join-Path $KilnRoot "README.md")) {
    Copy-Item -LiteralPath (Join-Path $KilnRoot "README.md") -Destination (Join-Path $WinOutDir "README.md") -Force
}

Write-Host "=== 2. Publishing Kiln linux-x64 single-file binary ==="
New-Item -ItemType Directory -Force -Path $LinuxOutDir | Out-Null
& $DotnetExe publish $Csproj `
    -c Release -r linux-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $LinuxOutDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish linux-x64 failed with exit code $LASTEXITCODE" }

Copy-Item -LiteralPath (Join-Path $LinuxOutDir "Kiln") -Destination $LinuxBinDest -Force
$launchShSrc = Join-Path $KilnRoot "launch_kiln.sh"
if (Test-Path -LiteralPath $launchShSrc) {
    ConvertTo-UnixLf $launchShSrc
    $launchShDst = Join-Path $LinuxOutDir "launch_kiln.sh"
    Copy-Item -LiteralPath $launchShSrc -Destination $launchShDst -Force
    ConvertTo-UnixLf $launchShDst
}
$iconSrc = Join-Path $KilnRoot "src\Assets\kiln-icon.png"
if (Test-Path -LiteralPath $iconSrc) {
    Copy-Item -LiteralPath $iconSrc -Destination (Join-Path $LinuxOutDir "kiln.png") -Force
}
if (Test-Path -LiteralPath (Join-Path $KilnRoot "LICENSE")) {
    Copy-Item -LiteralPath (Join-Path $KilnRoot "LICENSE") -Destination (Join-Path $LinuxOutDir "LICENSE") -Force
}

Write-Host "=== 3. Running Kiln.exe --self-test ==="
& $WinExeDest --self-test
if ($LASTEXITCODE -ne 0) { throw "Kiln.exe --self-test failed with exit code $LASTEXITCODE" }

Write-Host "=== DONE ==="
Write-Host "  Windows: $WinExeDest (and $WinOutDir\Kiln.exe)"
Write-Host "  Linux:   $LinuxBinDest (and $LinuxOutDir\Kiln)"
