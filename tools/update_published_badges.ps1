[CmdletBinding()]
param(
    [string]$Repo,
    [switch]$All,
    [Nullable[bool]]$Playable,
    [Nullable[bool]]$Finished,
    [Nullable[double]]$DecompPercent,
    [Nullable[double]]$PcPortPercent,
    [switch]$UpdateReadme,
    [switch]$Commit,
    [switch]$Push
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not $All -and [string]::IsNullOrWhiteSpace($Repo)) {
    throw 'Specify either -Repo <name> or -All.'
}

$kilnRoot = Split-Path -Parent $PSScriptRoot
$hubRoot = Split-Path -Parent $kilnRoot
$publishedRoot = Join-Path $hubRoot 'Shared\Published'
$metadataPath = Join-Path $kilnRoot 'userdata\game_metadata.json'
$projectCachePath = Join-Path $kilnRoot 'userdata\golem_project_cache.json'

$gitCandidates = @(
    'R:\applications\Antigravity\Data\AppData\Local\Programs\Git\cmd\git.exe',
    "$env:ProgramFiles\Git\cmd\git.exe",
    "$env:LOCALAPPDATA\Programs\Git\cmd\git.exe"
)
$gitExe = $gitCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (($Commit -or $Push) -and -not $gitExe) {
    throw 'git.exe not found.'
}

$excludedRepos = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
@('PS1-silent-hill', 'PS2-kings-field-iv', 'sh1ps1', 'kf4ps2') | ForEach-Object { [void]$excludedRepos.Add($_) }

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

function Write-Utf8Lf {
    param(
        [string]$Path,
        [string]$Content
    )
    $parent = Split-Path -Parent $Path
    if (-not [string]::IsNullOrWhiteSpace($parent) -and -not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
    $normalized = ($Content -replace "`r`n", "`n") -replace "`r", "`n"
    [System.IO.File]::WriteAllText($Path, $normalized, $utf8NoBom)
}

function Measure-BadgeSegmentWidth {
    param([string]$Text)
    if ([string]::IsNullOrEmpty($Text)) { return 28 }
    [double]$sum = 0.0
    foreach ($ch in $Text.ToCharArray()) {
        if ("iIl1.,:;|!'".IndexOf($ch) -ge 0) {
            $sum += 4.0
        } elseif ("mwMW@%".IndexOf($ch) -ge 0) {
            $sum += 9.5
        } elseif ([char]::IsUpper($ch)) {
            $sum += 7.5
        } else {
            $sum += 6.5
        }
    }
    return [Math]::Max(28, [int][Math]::Ceiling($sum) + 12)
}

function Escape-XmlText {
    param([string]$Text)
    return $Text.Replace('&', '&amp;').Replace('<', '&lt;').Replace('>', '&gt;').Replace('"', '&quot;').Replace("'", '&apos;')
}

function New-BadgeSvg {
    param(
        [string]$Label,
        [string]$Value,
        [string]$HexColor
    )
    $lw = Measure-BadgeSegmentWidth $Label
    $vw = Measure-BadgeSegmentWidth $Value
    $totalW = $lw + $vw
    $inv = [System.Globalization.CultureInfo]::InvariantCulture
    $lx = ($lw / 2.0).ToString('0.#', $inv)
    $vx = ($lw + ($vw / 2.0)).ToString('0.#', $inv)
    $safeLabel = Escape-XmlText $Label
    $safeValue = Escape-XmlText $Value
    $safeColor = Escape-XmlText $HexColor
    $title = "${safeLabel}: ${safeValue}"

    $svg = @"
<svg xmlns="http://www.w3.org/2000/svg" width="$totalW" height="20" role="img" aria-label="$title">
  <title>$title</title>
  <linearGradient id="s" x2="0" y2="100%">
    <stop offset="0" stop-color="#bbb" stop-opacity=".1"/>
    <stop offset="1" stop-opacity=".1"/>
  </linearGradient>
  <clipPath id="r">
    <rect width="$totalW" height="20" rx="3" fill="#fff"/>
  </clipPath>
  <g clip-path="url(#r)">
    <rect width="$lw" height="20" fill="#555"/>
    <rect x="$lw" width="$vw" height="20" fill="$safeColor"/>
    <rect width="$totalW" height="20" fill="url(#s)"/>
  </g>
  <g fill="#fff" text-anchor="middle" font-family="Verdana,Geneva,DejaVu Sans,sans-serif" font-size="11">
    <text x="$lx" y="15" fill="#010101" fill-opacity=".3">$safeLabel</text>
    <text x="$lx" y="14">$safeLabel</text>
    <text x="$vx" y="15" fill="#010101" fill-opacity=".3">$safeValue</text>
    <text x="$vx" y="14">$safeValue</text>
  </g>
</svg>
"@
    return ($svg -replace "`r`n", "`n").TrimEnd("`n") + "`n"
}

function Format-PercentBadge {
    param([double]$Pct)
    $clamped = [Math]::Max(0.0, [Math]::Min(100.0, $Pct))
    if ($clamped -ge 99.95) {
        return @{ Text = '100%'; Color = '#4c1' }
    } elseif ($clamped -gt 0.0) {
        return @{ Text = ($clamped.ToString('0.#', [System.Globalization.CultureInfo]::InvariantCulture) + '%'); Color = '#007ec6' }
    } else {
        return @{ Text = '0%'; Color = '#9f9f9f' }
    }
}

function Parse-PercentFromLabel {
    param([string]$Label)
    if ([string]::IsNullOrWhiteSpace($Label)) { return $null }
    $m = [regex]::Match($Label, '(\d+(?:\.\d+)?)\s*%')
    if ($m.Success) {
        [double]$val = 0.0
        if ([double]::TryParse($m.Groups[1].Value, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$val)) {
            return $val
        }
    }
    return $null
}

$metadataGames = @{}
if (Test-Path -LiteralPath $metadataPath) {
    $metaJson = Get-Content -LiteralPath $metadataPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($metaJson -and $metaJson.Games) {
        foreach ($prop in $metaJson.Games.PSObject.Properties) {
            $metadataGames[$prop.Name.ToLowerInvariant()] = $prop.Value
        }
    }
}

$cacheByTitle = @{}
if (Test-Path -LiteralPath $projectCachePath) {
    $cacheJson = Get-Content -LiteralPath $projectCachePath -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($entry in $cacheJson) {
        if ($entry -and $entry.Snapshot -and $entry.Snapshot.Title) {
            $cacheByTitle[$entry.Snapshot.Title.ToLowerInvariant()] = $entry.Snapshot
        }
    }
}

$targetDirs = @()
if ($All) {
    $targetDirs = Get-ChildItem -LiteralPath $publishedRoot -Directory | Where-Object {
        $hasDecomp = (Test-Path -LiteralPath (Join-Path $_.FullName 'kiln_decomp')) -or (Test-Path -LiteralPath (Join-Path $_.FullName 'Kiln Decomp'))
        $hasPort = (Test-Path -LiteralPath (Join-Path $_.FullName 'golem_pc_port')) -or (Test-Path -LiteralPath (Join-Path $_.FullName 'Golem PC Port'))
        -not $excludedRepos.Contains($_.Name) -and $hasDecomp -and $hasPort
    } | Sort-Object Name
} else {
    if ($excludedRepos.Contains($Repo)) {
        throw "Repository '$Repo' is excluded from unified Decomp & PC Port badge updates."
    }
    $singleDir = Join-Path $publishedRoot $Repo
    if (-not (Test-Path -LiteralPath $singleDir)) {
        throw "Published repository directory not found: $singleDir"
    }
    $hasDecomp = (Test-Path -LiteralPath (Join-Path $singleDir 'kiln_decomp')) -or (Test-Path -LiteralPath (Join-Path $singleDir 'Kiln Decomp'))
    $hasPort = (Test-Path -LiteralPath (Join-Path $singleDir 'golem_pc_port')) -or (Test-Path -LiteralPath (Join-Path $singleDir 'Golem PC Port'))
    if (-not $hasDecomp -or -not $hasPort) {
        throw "Repository '$Repo' does not have both 'kiln_decomp' and 'golem_pc_port' folders."
    }
    $targetDirs = @(Get-Item -LiteralPath $singleDir)
}

function Get-GitToken {
    $tok = $env:GH_TOKEN
    if ([string]::IsNullOrWhiteSpace($tok)) { $tok = $env:GITHUB_TOKEN }
    if ([string]::IsNullOrWhiteSpace($tok)) { $tok = [System.Environment]::GetEnvironmentVariable('GH_TOKEN', 'User') }
    if ([string]::IsNullOrWhiteSpace($tok)) { $tok = [System.Environment]::GetEnvironmentVariable('GITHUB_TOKEN', 'User') }
    return $tok
}

function Invoke-GitCapture {
    param(
        [string[]]$GitArgs
    )
    $prevPref = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $gitExe @GitArgs 2>&1 | ForEach-Object { "$_" }
        $exitCode = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prevPref
    }
    return [PSCustomObject]@{
        ExitCode = $exitCode
        Output   = $output
    }
}

$badgeBlockReplacement = @"
  <p>
    <img src=".github/badges/badge-decomp.svg" alt="Decomp Status" />
    <img src=".github/badges/badge-pc-port.svg" alt="PC Port Status" />
    <br />
    <img src=".github/badges/badge-playable.svg" alt="Playable" />
    <img src=".github/badges/badge-finished.svg" alt="Finished" />
  </p>
"@ -replace "`r`n", "`n"
$badgeBlockReplacement = $badgeBlockReplacement.TrimEnd("`n")

$importantNotice = @"
> [!IMPORTANT]
> **Not a Vanilla Recomp:** This is a **heavily modded PC port** built to the personal standards of [SheeshFr](https://github.com/sheeshfr), the author of all these projects. **Do not come looking for a vanilla experience.** If this game doesn't have a vanilla recomp yet and you want one, I am not going to make a vanilla PC port for you — use **[Kiln](https://github.com/Golem-and-Kiln/kiln)** to make it yourself.
"@ -replace "`r`n", "`n"
$importantNotice = $importantNotice.TrimEnd("`n")

foreach ($dirObj in $targetDirs) {
    $repoName = $dirObj.Name
    $pubDir = $dirObj.FullName
    $manifestPath = Join-Path $pubDir '.golem-published.json'
    if (-not (Test-Path -LiteralPath $manifestPath)) {
        Write-Warning "Skipping ${repoName}: missing .golem-published.json"
        continue
    }

    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($manifest.PSObject.Properties['isFork'] -and $manifest.isFork -eq $true) {
        Write-Warning "Skipping ${repoName}: marked as fork"
        continue
    }

    $gameKey = if ($manifest.PSObject.Properties['gameKey']) { [string]$manifest.gameKey } else { '' }
    $rawTitle = if ($manifest.PSObject.Properties['rawTitle']) { [string]$manifest.rawTitle } else { '' }
    $displayTitle = if ($manifest.PSObject.Properties['displayTitle']) { [string]$manifest.displayTitle } else { '' }

    # Determine DecompPercent
    [double]$resolvedDecompPct = 100.0
    if ($null -ne $DecompPercent) {
        $resolvedDecompPct = [double]$DecompPercent
    } else {
        $summaryPath = Join-Path $pubDir 'kiln_decomp\docs\progress\summary.json'
        if (-not (Test-Path -LiteralPath $summaryPath)) {
            $summaryPath = Join-Path $pubDir 'Kiln Decomp\docs\progress\summary.json'
        }
        $foundDecomp = $false
        if (Test-Path -LiteralPath $summaryPath) {
            try {
                $sumObj = Get-Content -LiteralPath $summaryPath -Raw -Encoding UTF8 | ConvertFrom-Json
                if ($sumObj.measures -and $null -ne $sumObj.measures.complete_code_percent) {
                    $resolvedDecompPct = [double]$sumObj.measures.complete_code_percent
                    $foundDecomp = $true
                }
            } catch {}
        }
        if (-not $foundDecomp -and -not [string]::IsNullOrWhiteSpace($rawTitle) -and $cacheByTitle.ContainsKey($rawTitle.ToLowerInvariant())) {
            $snap = $cacheByTitle[$rawTitle.ToLowerInvariant()]
            $parsed = Parse-PercentFromLabel ([string]$snap.PrimaryPctLabel)
            if ($null -ne $parsed) { $resolvedDecompPct = [double]$parsed }
        }
    }

    # Determine PcPortPercent
    [double]$resolvedPcPortPct = 100.0
    if ($null -ne $PcPortPercent) {
        $resolvedPcPortPct = [double]$PcPortPercent
    } else {
        $snap = $null
        if (-not [string]::IsNullOrWhiteSpace($rawTitle) -and $cacheByTitle.ContainsKey($rawTitle.ToLowerInvariant())) {
            $snap = $cacheByTitle[$rawTitle.ToLowerInvariant()]
        } elseif (-not [string]::IsNullOrWhiteSpace($displayTitle) -and $cacheByTitle.ContainsKey($displayTitle.ToLowerInvariant())) {
            $snap = $cacheByTitle[$displayTitle.ToLowerInvariant()]
        }
        if ($snap) {
            $parsedPort = Parse-PercentFromLabel ([string]$snap.SecondaryPctLabel)
            if ($null -ne $parsedPort) { $resolvedPcPortPct = [double]$parsedPort }
        }
    }

    # Determine Playable boolean
    $metaRecord = $null
    if (-not [string]::IsNullOrWhiteSpace($gameKey) -and $metadataGames.ContainsKey($gameKey.ToLowerInvariant())) {
        $metaRecord = $metadataGames[$gameKey.ToLowerInvariant()]
    }
    $isPlayableLabel = $false
    if ($metaRecord -and $metaRecord.PSObject.Properties['CustomCardLabel'] -and -not [string]::IsNullOrWhiteSpace([string]$metaRecord.CustomCardLabel)) {
        $lbl = ([string]$metaRecord.CustomCardLabel).Trim()
        $isPlayableLabel = $lbl.Equals('Playable', [System.StringComparison]::OrdinalIgnoreCase) -or $lbl.Equals('In-Progress', [System.StringComparison]::OrdinalIgnoreCase)
    }

    [bool]$resolvedFinished = $false
    if ($null -ne $Finished) {
        $resolvedFinished = [bool]$Finished
    } elseif ($manifest.PSObject.Properties['badgeFinished'] -and $null -ne $manifest.badgeFinished) {
        $resolvedFinished = [bool]$manifest.badgeFinished
    } elseif ($manifest.PSObject.Properties['isPlayable'] -and $null -ne $manifest.isPlayable) {
        $resolvedFinished = [bool]$manifest.isPlayable
    }

    [bool]$resolvedPlayable = $false
    if ($null -ne $Playable) {
        $resolvedPlayable = [bool]$Playable
    } elseif ($manifest.PSObject.Properties['badgePlayable'] -and $null -ne $manifest.badgePlayable) {
        $resolvedPlayable = [bool]$manifest.badgePlayable
    } else {
        $resolvedPlayable = $isPlayableLabel -or $resolvedFinished
    }

    # Persist badgePlayable and badgeFinished into .golem-published.json without disturbing existing keys
    if ($manifest.PSObject.Properties['badgePlayable']) {
        $manifest.badgePlayable = $resolvedPlayable
    } else {
        $manifest | Add-Member -MemberType NoteProperty -Name 'badgePlayable' -Value $resolvedPlayable
    }
    if ($manifest.PSObject.Properties['badgeFinished']) {
        $manifest.badgeFinished = $resolvedFinished
    } else {
        $manifest | Add-Member -MemberType NoteProperty -Name 'badgeFinished' -Value $resolvedFinished
    }
    $manifestJsonOut = ($manifest | ConvertTo-Json -Depth 10) + "`n"
    Write-Utf8Lf -Path $manifestPath -Content $manifestJsonOut

    # Generate the 4 SVG badges in .github/badges/
    $badgesDir = Join-Path $pubDir '.github\badges'
    $decompFmt = Format-PercentBadge $resolvedDecompPct
    $pcPortFmt = Format-PercentBadge $resolvedPcPortPct
    $playableText = if ($resolvedPlayable) { 'Yes' } else { 'No' }
    $playableColor = if ($resolvedPlayable) { '#4c1' } else { '#e05d44' }
    $finishedText = if ($resolvedFinished) { 'Yes' } else { 'No' }
    $finishedColor = if ($resolvedFinished) { '#4c1' } else { '#e05d44' }

    $badgeDecompPath = Join-Path $badgesDir 'badge-decomp.svg'
    $badgePcPortPath = Join-Path $badgesDir 'badge-pc-port.svg'
    $badgePlayablePath = Join-Path $badgesDir 'badge-playable.svg'
    $badgeFinishedPath = Join-Path $badgesDir 'badge-finished.svg'

    Write-Utf8Lf -Path $badgeDecompPath -Content (New-BadgeSvg -Label 'Decomp Status' -Value $decompFmt.Text -HexColor $decompFmt.Color)
    Write-Utf8Lf -Path $badgePcPortPath -Content (New-BadgeSvg -Label 'PC Port Status' -Value $pcPortFmt.Text -HexColor $pcPortFmt.Color)
    Write-Utf8Lf -Path $badgePlayablePath -Content (New-BadgeSvg -Label 'Playable' -Value $playableText -HexColor $playableColor)
    Write-Utf8Lf -Path $badgeFinishedPath -Content (New-BadgeSvg -Label 'Finished' -Value $finishedText -HexColor $finishedColor)

    # Optionally update README.md
    $readmePath = Join-Path $pubDir 'README.md'
    if ($UpdateReadme -and (Test-Path -LiteralPath $readmePath)) {
        $readmeRaw = [System.IO.File]::ReadAllText($readmePath, $utf8NoBom)
        $readme = ($readmeRaw -replace "`r`n", "`n") -replace "`r", "`n"

        # Replace either the old 3-badge <p> block or an existing 2x2 badge <p> block
        $badgePattern = '(?s)[ \t]*<p>\s*<img\s+src="(?:(?:kiln_decomp|Kiln%20Decomp)/docs/progress/badge-progress\.svg|\.github/badges/badge-decomp\.svg)"[^>]*/>\s*.*?</p>'
        if ([regex]::IsMatch($readme, $badgePattern)) {
            $readme = [regex]::Replace($readme, $badgePattern, $badgeBlockReplacement, 1)
        } else {
            Write-Warning "${repoName}: Could not locate badge <p> block in README.md"
        }

        # Remove any existing Not a Vanilla Recomp [!IMPORTANT] block so we always place it cleanly right after </div>
        $existingNoticePattern = '(?m)\n*> \[!IMPORTANT\][ \t]*\n> \*\*Not a Vanilla Recomp:\*\*[^\n]*\n*'
        if ([regex]::IsMatch($readme, $existingNoticePattern)) {
            $readme = [regex]::Replace($readme, $existingNoticePattern, "`n`n", 1)
        }

        # Insert [!IMPORTANT] notice directly underneath Play it via Golem NOW! (right after </div>, above ---)
        $divEndPattern = '(?m)^</div>[ \t]*$'
        $mDivEnd = [regex]::Match($readme, $divEndPattern)
        if ($mDivEnd.Success) {
            $insertPos = $mDivEnd.Index + $mDivEnd.Length
            $before = $readme.Substring(0, $insertPos)
            $after = $readme.Substring($insertPos).TrimStart("`n")
            $readme = $before + "`n`n" + $importantNotice + "`n`n" + $after
        } else {
            Write-Warning "${repoName}: Could not locate '</div>' in README.md"
        }

        Write-Utf8Lf -Path $readmePath -Content $readme
    }

    Write-Output ("UPDATED_FILES: $repoName | Decomp=$($decompFmt.Text) | PCPort=$($pcPortFmt.Text) | Playable=$playableText | Finished=$finishedText")

    if ($Commit) {
        $filesToStage = @(
            '.github/badges/badge-decomp.svg',
            '.github/badges/badge-pc-port.svg',
            '.github/badges/badge-playable.svg',
            '.github/badges/badge-finished.svg'
        )
        if ($UpdateReadme) {
            $filesToStage += 'README.md'
        }
        $addRes = Invoke-GitCapture -GitArgs (@('-C', $pubDir, 'add', '--') + $filesToStage)
        if ($addRes.ExitCode -ne 0) {
            throw "git add failed for ${repoName}: $($addRes.Output -join ' ')"
        }

        $diffRes = Invoke-GitCapture -GitArgs @('-C', $pubDir, 'diff', '--cached', '--name-only')
        $staged = @($diffRes.Output | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        if ($staged.Count -gt 0) {
            $commitMsg = if ($UpdateReadme) {
                'Update README with 2x2 status badges and non-vanilla port notice'
            } else {
                'Update status badges'
            }
            $commitRes = Invoke-GitCapture -GitArgs @('-C', $pubDir, 'commit', '-m', $commitMsg)
            if ($commitRes.ExitCode -ne 0) {
                throw "git commit failed for ${repoName}: $($commitRes.Output -join ' ')"
            }
            Write-Output "COMMITTED: $repoName ($($staged -join ', '))"
        } else {
            Write-Output "NO_CHANGES_TO_COMMIT: $repoName"
        }
    }

    if ($Push) {
        $pushRes = Invoke-GitCapture -GitArgs @('-C', $pubDir, 'push', 'origin', 'main')
        if ($pushRes.ExitCode -ne 0) {
            $tok = Get-GitToken
            if (-not [string]::IsNullOrWhiteSpace($tok)) {
                $pair = "x-access-token:$tok"
                $b64 = [Convert]::ToBase64String([System.Text.Encoding]::ASCII.GetBytes($pair))
                $pushRes2 = Invoke-GitCapture -GitArgs @('-c', "http.https://github.com/.extraheader=AUTHORIZATION: basic $b64", '-C', $pubDir, 'push', 'origin', 'main')
                if ($pushRes2.ExitCode -ne 0) {
                    throw "git push failed for ${repoName}: $($pushRes2.Output -join ' ')"
                }
            } else {
                throw "git push failed for ${repoName}: $($pushRes.Output -join ' ')"
            }
        }
        Write-Output "PUSHED: $repoName -> origin/main"
    }
}
