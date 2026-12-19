param(
    [string]$Game = "",
    [ValidateSet("", "Playable", "Finished")][string]$Scope = "",
    [switch]$MarkFinished,
    [switch]$MarkPlayable,
    [switch]$SkipCodePush,
    [switch]$SkipReleaseUpload,
    [string]$Notes = ""
)

$ErrorActionPreference = "Stop"

$KilnRoot = Split-Path -Parent $PSScriptRoot
$WorkspaceRoot = Split-Path -Parent $KilnRoot
$PublishedRoot = Join-Path $WorkspaceRoot "Shared\Published"
$MetadataPath = Join-Path $KilnRoot "userdata\game_metadata.json"
$BadgeScript = Join-Path $KilnRoot "tools\update_published_badges.ps1"
$KilnExe = Join-Path $KilnRoot "Kiln.exe"
if (-not (Test-Path -LiteralPath $KilnExe)) {
    $KilnExe = Join-Path $KilnRoot "src\Kiln\bin\Release\net8.0\Kiln.exe"
}

$GitExe = @(
    "R:\applications\Antigravity\Data\AppData\Local\Programs\Git\cmd\git.exe",
    "C:\Program Files\Git\cmd\git.exe",
    "git"
) | Where-Object { $_ -eq "git" -or (Test-Path -LiteralPath $_) } | Select-Object -First 1

$PythonExe = (Get-Command python).Source

if (-not $Game -and -not $Scope) {
    throw "Specify either -Game <RepoNameOrSlug> or -Scope <Playable|Finished>."
}
if ($MarkFinished -and $MarkPlayable) {
    throw "Pass only one of -MarkFinished or -MarkPlayable."
}

$tok = [System.Environment]::GetEnvironmentVariable("GH_TOKEN", "User")
if ([string]::IsNullOrWhiteSpace($tok)) { $tok = $env:GH_TOKEN }
if ([string]::IsNullOrWhiteSpace($tok)) { $tok = [System.Environment]::GetEnvironmentVariable("GITHUB_TOKEN", "User") }
if ([string]::IsNullOrWhiteSpace($tok)) { $tok = $env:GITHUB_TOKEN }
if ([string]::IsNullOrWhiteSpace($tok)) {
    throw "GitHub PAT not found in GH_TOKEN or GITHUB_TOKEN."
}

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

function Write-JsonNoBom([string]$Path, $Obj) {
    $json = ($Obj | ConvertTo-Json -Depth 10).Replace("`r`n", "`n") + "`n"
    [System.IO.File]::WriteAllText($Path, $json, $utf8NoBom)
}

function Load-MetadataStore {
    if (-not (Test-Path -LiteralPath $MetadataPath)) { return $null }
    return (Get-Content -LiteralPath $MetadataPath -Raw -Encoding UTF8 | ConvertFrom-Json)
}

function Get-RepoTargets {
    $metaStore = Load-MetadataStore
    $metaGames = @{}
    if ($metaStore -and $metaStore.Games) {
        foreach ($p in $metaStore.Games.PSObject.Properties) {
            $metaGames[$p.Name.ToLowerInvariant()] = $p.Value
        }
    }

    $targets = @()
    Get-ChildItem -LiteralPath $PublishedRoot -Directory | Sort-Object Name | ForEach-Object {
        $pubDir = $_.FullName
        $manifestPath = Join-Path $pubDir ".golem-published.json"
        if (-not (Test-Path -LiteralPath $manifestPath)) { return }
        $m = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $gKey = ([string]$m.gameKey).ToLowerInvariant()
        $metaRec = if ($gKey -and $metaGames.ContainsKey($gKey)) { $metaGames[$gKey] } else { $null }
        $label = if ($metaRec -and $metaRec.PSObject.Properties['CustomCardLabel']) { [string]$metaRec.CustomCardLabel } else { "" }
        $isPlayableLabel = $label.Trim().Equals("Playable", [System.StringComparison]::OrdinalIgnoreCase) -or $label.Trim().Equals("In-Progress", [System.StringComparison]::OrdinalIgnoreCase)
        $isFin = ([bool]$m.isPlayable) -or ($m.PSObject.Properties['badgeFinished'] -and $m.badgeFinished -eq $true)
        $isPlay = $isFin -or $isPlayableLabel -or ($m.PSObject.Properties['badgePlayable'] -and $m.badgePlayable -eq $true)

        $include = $false
        if ($Game) {
            $needle = $Game.Trim().ToLowerInvariant()
            if ($_.Name.ToLowerInvariant() -eq $needle -or $gKey -eq $needle -or ([string]$m.rawTitle).ToLowerInvariant() -eq $needle -or ([string]$m.displayTitle).ToLowerInvariant() -eq $needle) {
                $include = $true
            }
        } elseif ($Scope -eq "Finished") {
            $include = $isFin
        } elseif ($Scope -eq "Playable") {
            $include = $isPlay -and (-not $isFin)
        }

        if ($include) {
            $targets += [pscustomobject]@{
                RepoName     = $_.Name
                PubDir       = $pubDir
                ManifestPath = $manifestPath
                Manifest     = $m
                GameKey      = [string]$m.gameKey
                RawTitle     = [string]$m.rawTitle
                DisplayTitle = [string]$m.displayTitle
                RepoUrl      = [string]$m.repoUrl
                IsFinished   = $isFin
                IsPlayable   = $isPlay
            }
        }
    }
    return $targets
}

function Parse-OwnerRepo([string]$Url) {
    if ($Url -match 'github\.com/([^/]+)/([^/]+?)(?:\.git)?/?$') {
        return @{ Owner = $Matches[1]; Repo = $Matches[2] }
    }
    throw "Cannot parse GitHub owner/repo from '$Url'."
}

function Set-Prop($Obj, [string]$Name, $Value) {
    if ($Obj.PSObject.Properties[$Name]) {
        $Obj.$Name = $Value
    } else {
        $Obj | Add-Member -MemberType NoteProperty -Name $Name -Value $Value
    }
}

$targets = @(Get-RepoTargets)
if ($targets.Count -eq 0) {
    throw "No matching published games found (Game='$Game', Scope='$Scope')."
}

$results = @()

foreach ($t in $targets) {
    $isFinished = if ($MarkFinished) { $true } elseif ($MarkPlayable) { $false } elseif ($Scope -eq "Finished") { $true } else { [bool]$t.IsFinished }
    $isPlayable = if ($MarkFinished -or $MarkPlayable -or $Scope -eq "Playable" -or $Scope -eq "Finished") { $true } else { [bool]$t.IsPlayable }
    $statusLabel = if ($isFinished) { "Finished" } elseif ($isPlayable) { "Playable" } else { "Working" }

    Write-Host ""
    Write-Host "=== [$statusLabel] $($t.RepoName) ($($t.DisplayTitle)) ==="

    # 1. Update local metadata label when explicitly promoting/demoting
    if ($MarkFinished -or $MarkPlayable) {
        $metaStore = Load-MetadataStore
        if ($metaStore -and $metaStore.Games -and $t.GameKey -and $metaStore.Games.PSObject.Properties[$t.GameKey]) {
            $rec = $metaStore.Games.($t.GameKey)
            if ($MarkFinished) {
                $curLbl = [string]$rec.CustomCardLabel
                if ($curLbl.Trim().Equals("Playable", [System.StringComparison]::OrdinalIgnoreCase) -or $curLbl.Trim().Equals("In-Progress", [System.StringComparison]::OrdinalIgnoreCase)) {
                    $rec.CustomCardLabel = $null
                }
            } elseif ($MarkPlayable) {
                $rec.CustomCardLabel = "Playable"
            }
            Write-JsonNoBom -Path $MetadataPath -Obj $metaStore
        }
    }

    # 2. Update .golem-published.json & golem_catalog.json
    $m = $t.Manifest
    Set-Prop $m "isPlayable" $isFinished
    Set-Prop $m "badgePlayable" $isPlayable
    Set-Prop $m "badgeFinished" $isFinished
    Set-Prop $m "lastSyncedUtc" ((Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"))
    Write-JsonNoBom -Path $t.ManifestPath -Obj $m

    $catalogPath = Join-Path $t.PubDir "golem_catalog.json"
    if (Test-Path -LiteralPath $catalogPath) {
        $cat = Get-Content -LiteralPath $catalogPath -Raw -Encoding UTF8 | ConvertFrom-Json
        Set-Prop $cat "isPlayable" ($isPlayable -or $isFinished)
        Set-Prop $cat "isFinished" $isFinished
        Write-JsonNoBom -Path $catalogPath -Obj $cat
    }

    # 3. Refresh SVG badges
    if (Test-Path -LiteralPath $BadgeScript) {
        & $BadgeScript -Repo $t.RepoName -Playable $isPlayable -Finished $isFinished
    }

    # Read port version & notes if present
    $portDir = Join-Path $KilnRoot "pc port\$($t.RawTitle)"
    $portVer = "1.0.0"
    $portNotes = ""
    $pvPath = Join-Path $portDir "port_version.json"
    if (Test-Path -LiteralPath $pvPath) {
        $pv = Get-Content -LiteralPath $pvPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($pv.version) { $portVer = ([string]$pv.version).TrimStart('v', 'V') }
        if ($pv.notes) { $portNotes = [string]$pv.notes }
    }
    $releaseTag = "v$portVer"
    $effectiveNotes = if (-not [string]::IsNullOrWhiteSpace($Notes)) { $Notes } elseif (-not [string]::IsNullOrWhiteSpace($portNotes)) { $portNotes } else { "$($t.DisplayTitle) $releaseTag ($statusLabel)" }

    # 4. Commit & push published repo
    $commitSha = "(skipped)"
    if (-not $SkipCodePush) {
        $b64 = [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes("x-access-token:$tok"))
        & $GitExe -C $t.PubDir add -A
        if ($LASTEXITCODE -ne 0) { throw "git add failed for $($t.RepoName)" }
        $pending = & $GitExe -C $t.PubDir status --porcelain
        if ($pending) {
            $commitMsg = "$($t.DisplayTitle) ${releaseTag}: $statusLabel — $effectiveNotes"
            & $GitExe -C $t.PubDir commit -m $commitMsg
            if ($LASTEXITCODE -ne 0) { throw "git commit failed for $($t.RepoName)" }
        }
        & $GitExe -C $t.PubDir -c "http.https://github.com/.extraheader=AUTHORIZATION: basic $b64" push origin main
        $pushCode = $LASTEXITCODE
        $b64 = $null
        if ($pushCode -ne 0) { throw "git push failed for $($t.RepoName) (exit $pushCode)" }
        $commitSha = (& $GitExe -C $t.PubDir rev-parse --short HEAD).Trim()
    } else {
        $commitSha = (& $GitExe -C $t.PubDir rev-parse --short HEAD).Trim()
    }

    # 5. Sync GitHub topics
    $ghInfo = Parse-OwnerRepo $t.RepoUrl
    $hdrs = @{
        Authorization  = "Bearer $tok"
        Accept         = "application/vnd.github+json"
        "User-Agent"   = "KilnPublisher/1.0"
    }
    $topicsUrl = "https://api.github.com/repos/$($ghInfo.Owner)/$($ghInfo.Repo)/topics"
    $existingTopics = @()
    try {
        $tr = Invoke-RestMethod -Uri $topicsUrl -Headers $hdrs -Method GET
        if ($tr.names) { $existingTopics = @($tr.names) }
    } catch {}
    $kept = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    foreach ($et in $existingTopics) {
        $norm = ([string]$et).Trim().ToLowerInvariant()
        if ($norm -and $norm -notin @("golem-finished", "golem-playable", "finished", "playable")) {
            [void]$kept.Add($norm)
        }
    }
    if ($isPlayable -or $isFinished) { [void]$kept.Add("golem-playable") }
    if ($isFinished) { [void]$kept.Add("golem-finished") }
    $mergedTopics = @($kept | Sort-Object)
    $topicsBody = (@{ names = $mergedTopics } | ConvertTo-Json -Compress)
    $null = Invoke-RestMethod -Uri $topicsUrl -Headers $hdrs -Method PUT -ContentType "application/json" -Body $topicsBody
    Write-Host "Topics synced: [$($mergedTopics -join ', ')]"

    # 6. Pack release zip via Kiln --pack-release & upload GitHub Release
    $assetSummary = "(skipped)"
    if (-not $SkipReleaseUpload) {
        $assetName = "$($t.RepoName)-${releaseTag}-win-x64.zip"
        $tempZip = Join-Path $env:TEMP $assetName
        if (Test-Path -LiteralPath $tempZip) { Remove-Item -LiteralPath $tempZip -Force }

        $cliOut = Join-Path $env:TEMP "kiln_pack_out_$($t.RepoName).json"
        $cliErr = Join-Path $env:TEMP "kiln_pack_err_$($t.RepoName).txt"
        $argLine = "--pack-release `"$($t.RawTitle)`" --out `"$tempZip`""
        $proc = Start-Process -FilePath $KilnExe -ArgumentList $argLine -NoNewWindow -Wait -PassThru -RedirectStandardOutput $cliOut -RedirectStandardError $cliErr
        $outText = if (Test-Path $cliOut) { Get-Content -LiteralPath $cliOut -Raw } else { "" }
        $errText = if (Test-Path $cliErr) { Get-Content -LiteralPath $cliErr -Raw } else { "" }
        Remove-Item -LiteralPath $cliOut, $cliErr -ErrorAction SilentlyContinue
        if ($proc.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $tempZip)) {
            throw "Kiln --pack-release failed for '$($t.RawTitle)' (exit $($proc.ExitCode)): $outText $errText"
        }
        $zipSize = (Get-Item -LiteralPath $tempZip).Length
        if ($zipSize -lt 4096) {
            throw "Packed release zip '$tempZip' is unexpectedly small ($zipSize bytes) — aborting upload."
        }

        $isPre = if ($isFinished) { "false" } else { "true" }
        $uploadPy = @'
import http.client, json, os, sys, urllib.error, urllib.parse, urllib.request

owner, repo, tag, name, body_text, is_pre_str, zip_path = sys.argv[1:8]
is_pre = (is_pre_str.lower() == "true")
tok = os.environ["KILN_GH_UPLOAD_TOKEN"]
headers = {
    "Authorization": f"Bearer {tok}",
    "Accept": "application/vnd.github+json",
    "User-Agent": "KilnPublisher/1.0",
}

def req_json(url, method="GET", payload=None):
    data = json.dumps(payload).encode("utf-8") if payload is not None else None
    hdrs = dict(headers)
    if data is not None:
        hdrs["Content-Type"] = "application/json"
    req = urllib.request.Request(url, data=data, headers=hdrs, method=method)
    with urllib.request.urlopen(req, timeout=30) as resp:
        return json.loads(resp.read().decode("utf-8"))

try:
    rel = req_json(f"https://api.github.com/repos/{owner}/{repo}/releases/tags/{urllib.parse.quote(tag)}")
    rel = req_json(
        f"https://api.github.com/repos/{owner}/{repo}/releases/{rel['id']}",
        method="PATCH",
        payload={"name": name, "body": body_text, "prerelease": is_pre},
    )
except urllib.error.HTTPError as e:
    if e.code != 404:
        raise
    rel = req_json(
        f"https://api.github.com/repos/{owner}/{repo}/releases",
        method="POST",
        payload={"tag_name": tag, "target_commitish": "main", "name": name, "body": body_text, "prerelease": is_pre},
    )

rel_id = rel["id"]
asset_name = os.path.basename(zip_path)
for a in rel.get("assets", []):
    if a["name"] == asset_name:
        del_req = urllib.request.Request(
            f"https://api.github.com/repos/{owner}/{repo}/releases/assets/{a['id']}",
            headers=headers,
            method="DELETE",
        )
        with urllib.request.urlopen(del_req, timeout=30) as _:
            pass

size = os.path.getsize(zip_path)
with open(zip_path, "rb") as fp:
    raw = fp.read()

conn = http.client.HTTPSConnection("uploads.github.com", timeout=600)
up_headers = dict(headers)
up_headers["Content-Type"] = "application/zip"
up_headers["Content-Length"] = str(size)
conn.request("POST", f"/repos/{owner}/{repo}/releases/{rel_id}/assets?name={urllib.parse.quote(asset_name)}", body=raw, headers=up_headers)
up_resp = conn.getresponse()
up_body = up_resp.read().decode("utf-8", errors="replace")
conn.close()
if up_resp.status not in (200, 201):
    raise RuntimeError(f"Asset upload failed HTTP {up_resp.status}: {up_body}")
print(f"UPLOADED {asset_name} ({size} bytes) -> {tag} (prerelease={is_pre})")
'@
        $releaseTitle = "$($t.DisplayTitle) $releaseTag"
        $releaseBody = "### $releaseTitle ($statusLabel)`n`n$effectiveNotes`n`nInstall or update automatically via **[Golem](https://github.com/Golem-and-Kiln/golem)**.`nNo copyrighted ROMs, ISOs, or retail assets are included — supply your own lawfully dumped copy locally."
        $env:KILN_GH_UPLOAD_TOKEN = $tok
        try {
            $upOut = $uploadPy | & $PythonExe - $ghInfo.Owner $ghInfo.Repo $releaseTag $releaseTitle $releaseBody $isPre $tempZip
            if ($LASTEXITCODE -ne 0) {
                throw "Release upload failed for $($t.RepoName): $upOut"
            }
            $assetSummary = ($upOut | Select-Object -Last 1)
            Write-Host $assetSummary
        } finally {
            Remove-Item Env:KILN_GH_UPLOAD_TOKEN -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath $tempZip -Force -ErrorAction SilentlyContinue
        }
    }

    # 6b. Update Golem-and-Kiln org profile README showcase when marking a game Finished
    $ShowcaseScript = Join-Path $KilnRoot "tools\update_org_finished_showcase.ps1"
    if ($MarkFinished -and -not $SkipCodePush -and (Test-Path -LiteralPath $ShowcaseScript)) {
        & $ShowcaseScript -RepoName $t.RepoName -Title $t.DisplayTitle
    }

    $results += [pscustomobject]@{
        Repo    = $t.RepoName
        Status  = $statusLabel
        Commit  = $commitSha
        Topics  = ($mergedTopics -join ",")
        Release = $releaseTag
        Asset   = $assetSummary
    }
}

Write-Host ""
Write-Host "=== SUMMARY ==="
$results | Format-Table -AutoSize
